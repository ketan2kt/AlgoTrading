using System.Globalization;
using System.Text.Json;
using System.Diagnostics;
using System.Collections.Concurrent;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    private readonly ConcurrentDictionary<string, ReplayInputTape> replayInputs = new(StringComparer.Ordinal);

    public Task RecordReplayCandlesAsync(string market, string engine, string series,
        IReadOnlyList<Candle> candles, CancellationToken token)
    {
        // Explicit market-data allowlist, not EF entities or configuration trees.
        // The source on each actual row is authoritative, not a later provider preference.
        var sources = candles.Select(x => x.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return RecordReplayInputAsync(market, engine, series,
            sources.Length == 0 ? "Unavailable" : string.Join("+", sources),
            candles.Select(c => new ReplayInputValue(
                string.Create(CultureInfo.InvariantCulture, $"{c.InstrumentId:N}/{c.Source}/{c.IntervalSeconds}/{c.OpenTimeUtc.UtcTicks}"),
                JsonSerializer.Serialize(new { c.InstrumentId, c.Source, c.OpenTimeUtc, c.IntervalSeconds,
                    c.Open, c.High, c.Low, c.Close, c.Volume, c.OpenInterest, c.IsValid }))).ToArray(), token);
    }

    public Task RecordReplayConfigurationAsync(string market, string engine, object safeConfiguration,
        CancellationToken token) => RecordReplayInputAsync(market, engine, "configuration", "System",
        [new ReplayInputValue("configuration", JsonSerializer.Serialize(safeConfiguration))], token);

    public Task RecordReplaySnapshotAsync(string market, string engine, string series, string source,
        object safeSnapshot, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(safeSnapshot);
        if (series == "underlying-observation" && replayCycle.Value is { } cycle)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("engineAtUtc", out var at) && at.TryGetDateTimeOffset(out var policyAt))
                cycle.PolicyAtUtc = policyAt;
        }
        if (series is "entry-option-quote" or "management-option-quote" && replayCycle.Value is { } quoteCycle)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("TradingSymbol", out var symbol) && symbol.GetString() is { } value)
                quoteCycle.QuoteSymbols[series] = value;
        }
        return RecordReplayInputAsync(market, engine, series, source, [new ReplayInputValue("snapshot", json)], token);
    }

    public Task RecordCurrentReplaySnapshotAsync(string series, string source, object safeSnapshot,
        CancellationToken token) => replayCycle.Value is { } cycle
        ? RecordReplaySnapshotAsync(cycle.Market, cycle.Engine, series, source, safeSnapshot, token)
        : Task.CompletedTask;

    public Task RecordCurrentReplayCandlesAsync(string series, IReadOnlyList<Candle> candles, CancellationToken token) =>
        replayCycle.Value is { } cycle ? RecordReplayCandlesAsync(cycle.Market, cycle.Engine, series, candles, token) : Task.CompletedTask;

    private async Task<bool> RecordReplayInputAsync(string market, string engine, string series,
        string source, IReadOnlyList<ReplayInputValue> inputs, CancellationToken token, bool linkToCycle = true,
        bool appendOnly = false)
    {
        var at = clock.GetUtcNow();
        var local = at.ToOffset(TimeSpan.FromHours(5.5));
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(9, 0) ||
            TimeOnly.FromDateTime(local.DateTime) > new TimeOnly(15, 35)) return false;
        var key = string.Create(CultureInfo.InvariantCulture, $"{local:yyyy-MM-dd}/{market}/{engine}/{series}");
        var timer = Stopwatch.StartNew();
        long waitMs = 0, computeMs = 0, tailMs = 0, appendMs = 0;
        await using var lane = await EnterCaptureLaneAsync(market, engine, token);
        waitMs = timer.ElapsedMilliseconds;
        try
        {
            // Availability is sampled after queue ownership, not before a
            // competing producer can overtake us. Raw policy/execution/source
            // clocks remain explicit payloads and are never retimed here.
            at = clock.GetUtcNow();
            // Daily/restart checkpoints are explicit epochs, never inferred continuity.
            var prefix = local.ToString("yyyy-MM-dd/", CultureInfo.InvariantCulture);
            foreach (var stale in replayInputs.Keys.Where(x => !x.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                replayInputs.TryRemove(stale, out _);
            if (!replayInputs.TryGetValue(key, out var tape)) tape = new ReplayInputTape();
            if (appendOnly)
            {
                var merged = tape.Snapshot.ToDictionary(x => x.Key, StringComparer.Ordinal);
                foreach (var input in inputs) merged[input.Key] = input;
                inputs = merged.Values.ToArray();
            }
            // A repeated 390-candle/prior-session read used to parse and hash
            // the entire tape before discovering that there was nothing to
            // append. Keep exact comparisons inside the same ordered lane.
            if (tape.LastObservedAtUtc is { } lastAt && at >= lastAt &&
                at - lastAt < TimeSpan.FromMinutes(1) && tape.HasSameInputState(source, inputs))
            {
                if (linkToCycle) LinkReplayInput(market, engine, tape.Head!);
                return true;
            }
            var frame = tape.Prepare(market, engine, series, source, at, inputs);
            // Repeated database reads do not create a second history copy or
            // overwhelm the shared spool. Input revisions/provider transitions
            // are immediate; identical input states retain a minute heartbeat.
            // Decision/execution clocks are a separate replay event stream.
            if (frame.Upserts.Count == 0 && frame.Removed.Count == 0 &&
                tape.LastSource == source && tape.LastObservedAtUtc is { } prior &&
                at - prior < TimeSpan.FromMinutes(1))
            {
                if (linkToCycle) LinkReplayInput(market, engine, tape.Head!);
                return true;
            }
            var record = new AnalysisEvidenceRecord(Guid.NewGuid(), "Information",
                $"ReplayInput.{market}.{engine}", $"Observed replay input: {series}", at,
                JsonSerializer.Serialize(frame));
            // Reuse the fsync/rename spool and idempotent database insert. No
            // database write or broker request is added to the decision loop.
            computeMs = timer.ElapsedMilliseconds - waitMs;
            var stageStart = timer.ElapsedMilliseconds;
            await new ReplayInputTailStore(Path.Combine(spool.Root, "input-tails")).SaveAsync(frame, token);
            tailMs = timer.ElapsedMilliseconds - stageStart;
            stageStart = timer.ElapsedMilliseconds;
            await spool.AppendAsync(record, token);
            appendMs = timer.ElapsedMilliseconds - stageStart;
            tape.Apply(frame);
            replayInputs[key] = tape;
            if (linkToCycle) LinkReplayInput(market, engine, frame);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Cancellation during tail/frame I/O has an uncertain commit point.
            // Do not reuse that epoch/sequence on a later deadline retry.
            replayInputs.TryRemove(key, out _);
            if (replayCycle.Value is { } cycle) cycle.Failures.Add(series + ": input persistence cancelled.");
            throw;
        }
        catch (Exception exception)
        {
            replayInputs.TryRemove(key, out _);
            if (replayCycle.Value is { } cycle) cycle.Failures.Add(series + ": input persistence failed.");
            LogReplayInputFailure(logger, market, series, exception);
            // Recording failure must not alter orders/risk. Next observation
            // starts a new checkpoint; replay cannot silently bridge the break.
            return false;
        }
        finally
        {
            var logKey = market + "/" + engine;
            if (timer.ElapsedMilliseconds >= 500 &&
                (!lastSlowReplayWrite.TryGetValue(logKey, out var logged) || at - logged >= TimeSpan.FromSeconds(20)))
            {
                lastSlowReplayWrite[logKey] = at;
                LogReplayWriteLatency(logger, market, engine, series, timer.ElapsedMilliseconds, waitMs, computeMs, tailMs, appendMs);
            }
        }
    }

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Critical,
        Message = "Replay input capture failed for {Market}/{Series}; continuity is unverified and the next capture starts a new epoch.")]
    private static partial void LogReplayInputFailure(Microsoft.Extensions.Logging.ILogger logger,
        string market, string series, Exception exception);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> lastSlowReplayWrite = new();

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Slow replay evidence {Market}/{Engine}/{Series}: total {TotalMs} ms, queue {QueueMs} ms, compute {ComputeMs} ms, tail {TailMs} ms, append {AppendMs} ms.")]
    private static partial void LogReplayWriteLatency(Microsoft.Extensions.Logging.ILogger logger,
        string market, string engine, string series, long totalMs, long queueMs, long computeMs, long tailMs, long appendMs);
}
