using System.Text.Json;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class EfReplayObservedInputStore(TradingDbContext db, TimeProvider clock, ReplayBlobStorage? cloud = null,
    ILogger<EfReplayObservedInputStore>? logger = null) : IReplayObservedInputStore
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
        var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        var archiveAvailable = cloud?.Enabled == true && (tradingDate < DateOnly.FromDateTime(local.DateTime) ||
            tradingDate == DateOnly.FromDateTime(local.DateTime) && TimeOnly.FromDateTime(local.DateTime) >= new TimeOnly(15, 40));
        var frozenRoot = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? AppContext.BaseDirectory,
            "data", "historical-replay", "runs", "observed-paths");
        IReadOnlyList<ReplayInputFrame> frames;
        try { frames = await FileHistoricalObservedInputPath.FreezeAsync(frozenRoot, ReadDatabaseAsync(token), token); }
        // The private archive is independent of DB availability. Cancellation or
        // corrupt DB content is NOT treated as permission to certify a subset.
        catch (Exception exception) when (archiveAvailable && exception is DbException or TimeoutException)
        { frames = Array.Empty<ReplayInputFrame>(); }
        if (archiveAvailable)
        {
            var integrity = ReplayObservedInputReader.Audit(frames, token);
            if (!integrity.CompleteInputJournal)
            {
                // Read the independent private copy when DB rows are missing or
                // incomplete. Keep valid observations; never manufacture a frame.
                using var lease = cloud!.PinInputs(tradingDate);
                await cloud.HydrateAsync("inputs", tradingDate, token);
                var directory = Path.Combine(cloud.CacheRoot, "inputs");
                if (Directory.Exists(directory))
                {
                    var pattern = tradingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-*.ndjson.gz";
                    var databaseFrames = frames;
                    frames = await FileHistoricalObservedInputPath.FreezeAsync(frozenRoot, MergeArchiveAsync(token), token);

                    async IAsyncEnumerable<ReplayInputFrame> MergeArchiveAsync([EnumeratorCancellation] CancellationToken cancellation)
                    {
                        var hashes = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var frame in databaseFrames)
                            if (hashes.Add(frame.Hash)) { cancellation.ThrowIfCancellationRequested(); yield return frame; }
                        long scanned = 0;
                        foreach (var path in Directory.EnumerateFiles(directory, pattern).Order(StringComparer.Ordinal))
                        {
                            await using var file = File.OpenRead(path);
                            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                            using var bounded = new HistoricalBoundedReadStream(gzip, 256L * 1024 * 1024);
                            using var reader = new StreamReader(bounded);
                            while (await reader.ReadLineAsync(cancellation) is { } line)
                            {
                                // Separate finite scan budget from the selected
                                // market's disk capacity; other indexes no longer
                                // consume its old 256 MB admission allowance.
                                if ((scanned += System.Text.Encoding.UTF8.GetByteCount(line) + 1L) > 8L * 1024 * 1024 * 1024 ||
                                    line.Length > SegmentedHistoricalObservedInputPath.LineBytes)
                                    throw new InvalidDataException("Input archive scan bound reached.");
                                var frame = JsonSerializer.Deserialize<ReplayInputFrame>(line) ?? throw new InvalidDataException("Input archive is empty.");
                                if (frame.Market == selected[0] && hashes.Add(frame.Hash)) yield return frame;
                            }
                        }
                    }
                }
            }
        }
        return frames;

        async IAsyncEnumerable<ReplayInputFrame> ReadDatabaseAsync([EnumeratorCancellation] CancellationToken cancellation)
        {
            DateTimeOffset? cursorAt = null;
            var cursorId = Guid.Empty;
            var pageNumber = 0;
            while (true)
            {
                // Keyset pages bound provider retry buffers too, unlike a single
                // streaming query under EF's retrying execution strategy.
                var timer = Stopwatch.StartNew();
                var page = await db.SystemEvents.AsNoTracking().Where(x => x.OccurredAtUtc >= start && x.OccurredAtUtc < end &&
                        types.Contains(x.EventType) && (cursorAt == null || x.OccurredAtUtc > cursorAt ||
                        x.OccurredAtUtc == cursorAt && x.Id.CompareTo(cursorId) > 0))
                    .OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id)
                    .Select(x => new { x.Id, x.OccurredAtUtc, x.DetailsJson }).Take(1000).ToArrayAsync(cancellation);
                pageNumber++;
                if (logger is not null && timer.ElapsedMilliseconds >= 1000)
                    SlowPage(logger, selected[0], pageNumber, page.Length, timer.ElapsedMilliseconds);
                foreach (var row in page)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var frame = row.DetailsJson is null ? null : JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson);
                    if (frame is null || frame.Market != selected[0]) throw new InvalidDataException("Replay input is missing or belongs to another market.");
                    yield return frame;
                }
                if (page.Length < 1000) yield break;
                cursorAt = page[^1].OccurredAtUtc;
                cursorId = page[^1].Id;
            }
        }
    }

    public async Task<ReplayObservedSessionAudit> AuditAsync(DateOnly tradingDate, string market, CancellationToken token)
    {
        var reports = new List<ReplayObservedMarketAudit>();
        foreach (var name in Markets(market))
        {
            var timer = Stopwatch.StartNew();
            var frames = await ReadAsync(tradingDate, name, token);
            var loadMs = timer.ElapsedMilliseconds;
            var result = ReplayObservedInputReader.Audit(frames, token);
            if (logger is not null) AuditTiming(logger, name, frames.Count, loadMs, timer.ElapsedMilliseconds - loadMs);
            reports.Add(new(name, frames.Count, result));
        }
        return new(tradingDate, clock.GetUtcNow(), reports);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replay input {Market} database page {Page} loaded {Count} rows in {ElapsedMs} ms.")]
    private static partial void SlowPage(ILogger logger, string market, int page, int count, long elapsedMs);
    [LoggerMessage(Level = LogLevel.Information, Message = "Replay audit {Market}: {Frames} frames, load/freeze {LoadMs} ms, integrity {AuditMs} ms.")]
    private static partial void AuditTiming(ILogger logger, string market, int frames, long loadMs, long auditMs);
}
