using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingSystem.Application.Research.Swing;

if (args.Length != 2) throw new ArgumentException("Usage: SwingOpportunityScanner <manifest.json> <output-directory>");
var stopwatch = Stopwatch.StartNew();
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var manifestFile = Path.GetFullPath(args[0]);
var root = Path.GetDirectoryName(manifestFile)!;
var manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(manifestFile), json) ?? throw new InvalidDataException("Manifest required.");
if (manifest.Markets.Length is < 1 or > 3 || manifest.Contracts.Length > 2000) throw new InvalidDataException("Manifest size limit exceeded.");
var receipts = new List<object>();
JsonElement[] Read(string relative)
{
    var path = Path.GetFullPath(Path.Combine(root, relative));
    if (Path.IsPathRooted(relative) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("History paths must stay within the manifest directory.");
    var data = File.ReadAllBytes(path);
    if (data.Length > 100_000_000) throw new InvalidDataException("History file too large.");
    receipts.Add(new { file = relative, sha256 = Convert.ToHexString(SHA256.HashData(data)), bytes = data.Length });
    using var doc = JsonDocument.Parse(data);
    if (doc.RootElement.GetProperty("status").GetString() != "success") throw new InvalidDataException("Provider history is not successful.");
    return doc.RootElement.GetProperty("data").GetProperty("candles").EnumerateArray().Select(r => r.Clone()).ToArray();
}
SwingDay[] Daily(string file) => Read(file).Select(r => new SwingDay(DateOnly.Parse(r[0].GetString()![..10], CultureInfo.InvariantCulture),
    r[1].GetDecimal(), r[2].GetDecimal(), r[3].GetDecimal(), r[4].GetDecimal(), r[5].GetInt64(), r.GetArrayLength() > 6 ? r[6].GetDecimal() : 0)).OrderBy(b => b.Date).ToArray();
SwingPriceBar[] Prices(string file, int minutes) => Read(file).Select(r => new SwingPriceBar(DateTimeOffset.Parse(r[0].GetString()!, CultureInfo.InvariantCulture),
    r[1].GetDecimal(), r[2].GetDecimal(), r[3].GetDecimal(), r[4].GetDecimal(), r[5].GetInt64(), minutes)).OrderBy(b => b.At).ToArray();
var markets = manifest.Markets.ToDictionary(m => m.Market, m => (IReadOnlyList<SwingDay>)Daily(m.DailyFile));
var hourly = manifest.Markets.Where(m => m.HourlyFile is not null).ToDictionary(m => m.Market, m => (IReadOnlyList<SwingPriceBar>)Prices(m.HourlyFile!, 60));
var histories = manifest.Contracts.Select(c => new SwingHistory(c.Contract, Daily(c.DailyFile),
    c.PriceFiles.SelectMany(p => Prices(p.File, p.Minutes)).GroupBy(p => DateOnly.FromDateTime(p.At.ToOffset(TimeSpan.FromHours(5.5)).DateTime))
        .SelectMany(day => day.Where(b => b.IntervalMinutes == day.Min(x => x.IntervalMinutes))
            .GroupBy(b => b.At).Select(g => g.Distinct().Count() == 1 ? g.First()
                : throw new InvalidDataException($"Conflicting price observations for {c.Contract.Key} at {g.Key:O}.")))
        .OrderBy(p => p.At).ToArray())).ToArray();
var loaded = stopwatch.Elapsed.TotalSeconds;
var output = Path.GetFullPath(args[1]); Directory.CreateDirectory(output);
var lines = new StringBuilder("# Swing scanner historical results\n\nCandle-modeled, one lot, separate from intraday. No orders.\n\n");
var studies = new List<SwingReplayReport>();
var scenarios = new[] { new SwingReplayOptions(), new SwingReplayOptions(TargetMultiple: 3),
    new SwingReplayOptions(Friction: .01m, EntryDelayMinutes: 5),
    new SwingReplayOptions(Friction: .01m, EntryDelayMinutes: 15),
    new SwingReplayOptions(Friction: .01m, EntryDelayMinutes: 30),
    new SwingReplayOptions(Friction: .02m, EntryDelayMinutes: 5) };
foreach (var options in scenarios.SelectMany(o => new[] { o with { EntryTiming = SwingEntryTiming.ImmediateBenchmark }, o }))
{
    var started = stopwatch.Elapsed.TotalSeconds;
    var result = SwingOpportunityReplay.Run(markets, histories, options, hourly);
    studies.Add(result);
    var name = $"target-{options.TargetMultiple}-friction-{options.Friction.ToString(CultureInfo.InvariantCulture)}-delay-{options.EntryDelayMinutes}-{options.EntryTiming}";
    await File.WriteAllTextAsync(Path.Combine(output, name + ".json"), JsonSerializer.Serialize(result, json));
    lines.AppendLine(CultureInfo.InvariantCulture, $"## {name}\n\nClosed net: {result.ClosedNet:N2}; closed-equity drawdown: {result.ClosedEquityDrawdown:N2}; peak premium capital: {result.PeakPremiumCapital:N2}.\n");
    lines.AppendLine("One lot; 30% research stop; maximum 15 supplied index sessions; targets based on entry plus friction. No stacking within an index.\n");
    lines.AppendLine("| Market | Wins | Losses | Unresolved | Closed net |\n|---|---:|---:|---:|---:|");
    foreach (var group in result.Trades.GroupBy(t => t.Market)) lines.AppendLine(CultureInfo.InvariantCulture,
        $"| {group.Key} | {group.Count(t => t.Net > 0)} | {group.Count(t => t.Net < 0)} | {group.Count(t => t.Net is null)} | {group.Sum(t => t.Net ?? 0):N2} |");
    lines.AppendLine("\n| Market | Signal | Entry | Contract | Outcome | Net after costs |\n|---|---|---|---|---|---:|");
    foreach (var t in result.Trades.OrderBy(t => t.Entered))
    {
        var c = histories.Single(h => h.Contract.Key == t.Contract).Contract;
        var label = FormattableString.Invariant($"{c.Strike}{c.Right} {c.Expiry:yyyy-MM-dd}");
        lines.AppendLine(CultureInfo.InvariantCulture, $"| {t.Market} | {t.SignalDate:yyyy-MM-dd} | {t.Entered:yyyy-MM-dd HH:mm} | {label} | {t.Outcome} | {(t.Net is { } n ? n.ToString("N2", CultureInfo.InvariantCulture) : "Unresolved / excluded")} |");
    }
    lines.AppendLine("\nEvery supplied session, including no-setup and uncovered sessions:\n");
    lines.AppendLine("| Session | Nifty | Bank Nifty | Sensex |\n|---|---|---|---|");
    foreach (var day in result.Scans.GroupBy(s => s.AsOf).OrderBy(g => g.Key))
    {
        string Cell(string market) => day.FirstOrDefault(s => s.Market == market)?.Status ?? "No index data";
        lines.AppendLine(CultureInfo.InvariantCulture, $"| {day.Key:yyyy-MM-dd} | {Cell("NIFTY")} | {Cell("BANKNIFTY")} | {Cell("SENSEX")} |");
    }
    Console.WriteLine($"{name}: scans={result.Scans.Count}, entries={result.Trades.Count}, closedNet={result.ClosedNet:F2}, seconds={stopwatch.Elapsed.TotalSeconds-started:F3}");
}
await File.WriteAllTextAsync(Path.Combine(output, "report.md"), lines.ToString());
var comparisons = scenarios.Select(o =>
{
    var before = studies.Single(s => s.Options == o with { EntryTiming = SwingEntryTiming.ImmediateBenchmark });
    var after = studies.Single(s => s.Options == o);
    string Identity(SwingReplayTrade t) => $"{t.Market}/{t.SignalDate:yyyy-MM-dd}/{t.Contract}";
    var audit = before.Trades.Select(old =>
    {
        var next = after.Trades.SingleOrDefault(t => Identity(t) == Identity(old));
        return new { old.Market, old.SignalDate, old.Contract, before = old, after = next,
            difference = old.Net is { } prior && next?.Net is { } updated ? updated - prior : (decimal?)null,
            losingHoldExtended = old.Net < 0 && next?.Net < 0 && next.Exited > old.Exited,
            status = old.Net > 0 ? next?.Net > 0 ? next.Net < old.Net ? "WinnerReduced" : "WinnerRetained" : "WinnerLostOrUnresolved"
                : old.Net < 0 ? next?.Net is null ? "LossRemovedOrUnresolved" : next.Net < old.Net ? "LossEnlarged" : "LossNotEnlarged"
                : "PreviouslyUnresolved" };
    }).ToArray();
    return new { options = o,
        markets = markets.Keys.Select(m => new { market = m,
            before = before.Trades.Where(t => t.Market == m).Sum(t => t.Net ?? 0),
            after = after.Trades.Where(t => t.Market == m).Sum(t => t.Net ?? 0),
            difference = after.Trades.Where(t => t.Market == m).Sum(t => t.Net ?? 0) - before.Trades.Where(t => t.Market == m).Sum(t => t.Net ?? 0) }),
        tradeAudit = audit,
        added = after.Trades.Where(t => before.Trades.All(old => Identity(old) != Identity(t))),
        daily = markets.SelectMany(m => m.Value.Select(d => new { market = m.Key, date = d.Date,
            before = before.Trades.Where(t => t.Market == m.Key && t.Exited is { } at && DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(5.5)).DateTime) == d.Date).Sum(t => t.Net ?? 0),
            after = after.Trades.Where(t => t.Market == m.Key && t.Exited is { } at && DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(5.5)).DateTime) == d.Date).Sum(t => t.Net ?? 0) })) };
}).ToArray();
await File.WriteAllTextAsync(Path.Combine(output, "comparison.json"), JsonSerializer.Serialize(comparisons, json));
var comparisonText = new StringBuilder("# Swing scanner entry comparison\n\nModeled after-cost results, one lot. Open and missing outcomes are excluded, not zero-value exits.\n\n");
foreach (var comparison in comparisons)
{
    comparisonText.AppendLine(CultureInfo.InvariantCulture, $"## Target {comparison.options.TargetMultiple}x with {comparison.options.Friction:P1} friction and {comparison.options.EntryDelayMinutes} minute delay\n");
    comparisonText.AppendLine("| Market | Immediate benchmark | Price bounded | Difference |\n|---|---:|---:|---:|");
    foreach (var m in comparison.markets) comparisonText.AppendLine(CultureInfo.InvariantCulture, $"| {m.market} | {m.before:N2} | {m.after:N2} | {m.difference:N2} |");
    comparisonText.AppendLine("\n| Market | Signal date | Matched outcome | Before net | After net | Longer losing hold |\n|---|---|---|---:|---:|---|");
    foreach (var t in comparison.tradeAudit) comparisonText.AppendLine(CultureInfo.InvariantCulture,
        $"| {t.Market} | {t.SignalDate:yyyy-MM-dd} | {t.status} | {t.before.Net?.ToString("N2", CultureInfo.InvariantCulture) ?? "Unresolved"} | {t.after?.Net?.ToString("N2", CultureInfo.InvariantCulture) ?? "Absent or unresolved"} | {t.losingHoldExtended} |");
    comparisonText.AppendLine("\nAdded entries and replacement outcomes:\n\n| Market | Signal date | Outcome | Net |\n|---|---|---|---:|");
    foreach (var t in comparison.added) comparisonText.AppendLine(CultureInfo.InvariantCulture,
        $"| {t.Market} | {t.SignalDate:yyyy-MM-dd} | {t.Outcome} | {t.Net?.ToString("N2", CultureInfo.InvariantCulture) ?? "Unresolved"} |");
    comparisonText.AppendLine("\nEvery supplied date, closed P&L booked on the exit date:\n\n| Market | Date | Before | After | Difference |\n|---|---|---:|---:|---:|");
    foreach (var d in comparison.daily) comparisonText.AppendLine(CultureInfo.InvariantCulture,
        $"| {d.market} | {d.date:yyyy-MM-dd} | {d.before:N2} | {d.after:N2} | {d.after - d.before:N2} |");
}
await File.WriteAllTextAsync(Path.Combine(output, "comparison.md"), comparisonText.ToString());
await File.WriteAllTextAsync(Path.Combine(output, "inputs.json"), JsonSerializer.Serialize(new { manifest, receipts, loadedSeconds = loaded, totalSeconds = stopwatch.Elapsed.TotalSeconds }, json));
Console.WriteLine($"Input load {loaded:F3}s; total {stopwatch.Elapsed.TotalSeconds:F3}s. Reports: {output}");

internal sealed record MarketFile(string Market, string DailyFile, string? HourlyFile);
internal sealed record PriceFile(string File, int Minutes);
internal sealed record ContractFile(SwingContract Contract, string DailyFile, PriceFile[] PriceFiles);
internal sealed record Manifest(MarketFile[] Markets, ContractFile[] Contracts);
