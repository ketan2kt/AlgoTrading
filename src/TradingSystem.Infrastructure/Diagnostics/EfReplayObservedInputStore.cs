using System.Text.Json;
using System.Globalization;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed class EfReplayObservedInputStore(TradingDbContext db, TimeProvider clock, ReplayBlobStorage? cloud = null) : IReplayObservedInputStore
{
    private static string[] Markets(string market) => market.ToLowerInvariant() switch
    {
        "all" => ["nifty", "sensex", "bank-nifty"],
        "nifty" => ["nifty"], "sensex" => ["sensex"], "bank-nifty" => ["bank-nifty"],
        _ => throw new ArgumentOutOfRangeException(nameof(market))
    };

    public async Task<IReadOnlyList<ReplayInputFrame>> ReadAsync(DateOnly tradingDate, string market, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tradingDate, default);
        var selected = Markets(market);
        if (selected.Length != 1) throw new ArgumentException("Read one market at a time; the all-market audit is bounded sequentially.", nameof(market));
        var types = selected.SelectMany(x => new[] { $"ReplayInput.{x}.regular", $"ReplayInput.{x}.positions",
            $"ReplayInput.{x}.market-data" }).ToArray();
        var start = new DateTimeOffset(tradingDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5.5)).ToUniversalTime();
        var end = start.AddDays(1);
        var rows = await db.SystemEvents.AsNoTracking().Where(x => x.OccurredAtUtc >= start && x.OccurredAtUtc < end &&
                types.Contains(x.EventType)).OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id)
            .Select(x => x.DetailsJson).Take(100001).ToArrayAsync(token);
        if (rows.Length > 100000) throw new InvalidDataException("Observed input audit bound reached; no partial export was certified.");
        var frames = new List<ReplayInputFrame>(rows.Length);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            frames.Add(row is null ? throw new InvalidDataException("Replay input is missing.") :
                JsonSerializer.Deserialize<ReplayInputFrame>(row) ?? throw new InvalidDataException("Replay input is empty."));
        }
        var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        if (cloud?.Enabled == true && (tradingDate < DateOnly.FromDateTime(local.DateTime) ||
            tradingDate == DateOnly.FromDateTime(local.DateTime) && TimeOnly.FromDateTime(local.DateTime) >= new TimeOnly(15, 40)))
        {
            var integrity = ReplayObservedInputReader.Read(frames, _ => { }, token);
            if (!integrity.CompleteInputJournal)
            {
                // Read the independent private copy when DB rows are missing or
                // incomplete. Keep valid observations; never manufacture a frame.
                using var lease = cloud.PinInputs(tradingDate);
                await cloud.HydrateAsync("inputs", tradingDate, token);
                var directory = Path.Combine(cloud.CacheRoot, "inputs");
                if (Directory.Exists(directory))
                {
                    var pattern = tradingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-*.ndjson.gz";
                    var hashes = frames.Select(x => x.Hash).ToHashSet(StringComparer.Ordinal);
                    long expanded = 0;
                    foreach (var path in Directory.EnumerateFiles(directory, pattern))
                    {
                        await using var file = File.OpenRead(path);
                        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                        using var reader = new StreamReader(gzip);
                        while (await reader.ReadLineAsync(token) is { } line)
                        {
                            if ((expanded += line.Length) > 256L * 1024 * 1024 || line.Length > 8 * 1024 * 1024)
                                throw new InvalidDataException("Input archive read bound reached.");
                            var frame = JsonSerializer.Deserialize<ReplayInputFrame>(line) ?? throw new InvalidDataException("Input archive is empty.");
                            if (frame.Market != selected[0] || !hashes.Add(frame.Hash)) continue;
                            if (frames.Count >= 100000) throw new InvalidDataException("Input frame bound reached.");
                            frames.Add(frame);
                        }
                    }
                }
            }
        }
        if (frames.Count == 0) return frames;
        var frozenRoot = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? AppContext.BaseDirectory,
            "data", "historical-replay", "runs", "observed-paths");
        return await FileHistoricalObservedInputPath.FreezeAsync(frozenRoot, frames, token);
    }

    public async Task<ReplayObservedSessionAudit> AuditAsync(DateOnly tradingDate, string market, CancellationToken token)
    {
        var reports = new List<ReplayObservedMarketAudit>();
        foreach (var name in Markets(market))
        {
            var frames = await ReadAsync(tradingDate, name, token);
            var result = ReplayObservedInputReader.Read(frames, _ => { }, token);
            reports.Add(new(name, frames.Count, result));
        }
        return new(tradingDate, clock.GetUtcNow(), reports);
    }
}
