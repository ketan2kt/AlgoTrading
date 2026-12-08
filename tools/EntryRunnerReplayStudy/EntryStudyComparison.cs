using System.Text.Json;
using System.Text.Json.Nodes;
using TradingSystem.Application.Execution;

// Compares independently simulated portfolios, never sums removed losers as
// savings. Incomplete runs share a conservative, flat completed-trade prefix.
internal static class EntryStudyComparison
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    internal sealed record Window(DateTimeOffset Start, DateTimeOffset End, int Contracts,
        string Settings, string InputKey, HistoricalReplayFill[] Positions,
        DateTimeOffset? UncertainFrom, string ApplicationSha256 = "");

    public static void Run(string beforeDirectory, string afterDirectory, string output)
    {
        if (File.Exists(output)) throw new IOException("Refusing to overwrite comparison evidence.");
        var files = Directory.GetFiles(beforeDirectory, "*.json")
            .Where(path => Path.GetFileName(path).StartsWith("nifty-", StringComparison.Ordinal) ||
                Path.GetFileName(path).StartsWith("sensex-", StringComparison.Ordinal) ||
                Path.GetFileName(path).StartsWith("bank-", StringComparison.Ordinal)).Order().ToArray();
        var rows = new List<object>();
        decimal totalBefore = 0m, totalAfter = 0m;
        var paired = 0; var unsupported = 0; var unpaired = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var candidate = Path.Combine(afterDirectory, name);
            if (!File.Exists(candidate)) { unpaired++; rows.Add(new { name, status = "Unpaired" }); continue; }
            var before = Read(file); var after = Read(candidate);
            var compared = Compare(before, after);
            if (!compared.Supported) unsupported++;
            else { paired++; totalBefore += compared.Before; totalAfter += compared.After; }
            rows.Add(new { name, beforeSource = Path.GetFullPath(file), afterSource = Path.GetFullPath(candidate),
                inputKey = before.InputKey, beforeApplicationSha256 = before.ApplicationSha256,
                afterApplicationSha256 = after.ApplicationSha256, comparison = compared });
        }
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            scope = "Current policy versus candidate on identical dated inputs/settings. Modeled costs; not actual-ledger totals. Incomplete sessions use the same flat supported prefix in both arms. Unsupported/unpaired rows are excluded from totals.",
            paired, unsupported, unpaired, totalBefore, totalAfter, difference = totalAfter - totalBefore, rows
        }, Json));
        Console.WriteLine($"{paired} comparable, {unsupported} unsupported, {unpaired} unpaired; net {totalBefore:F2} -> {totalAfter:F2}, difference {totalAfter-totalBefore:F2}");
    }

    internal static Window Read(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var applicationSha = root.GetProperty("applicationSha256").GetString()!;
        if (root.TryGetProperty("reports", out var reports))
            root = reports.GetArrayLength() == 1 ? reports[0] : throw new InvalidDataException("Expected exactly one Bank date per file.");
        var result = root.GetProperty("result").Deserialize<HistoricalReplayResult>(Json)!;
        var incomplete = result.MissingEntryQuoteCount + result.MissingExitQuoteCount +
            result.MissingAddOnQuoteCount + result.UnsupportedPartialCount > 0;
        DateTimeOffset? uncertain = null;
        if (incomplete)
        {
            foreach (var row in root.GetProperty("evidence").EnumerateArray())
            {
                var stage = row.GetProperty("Stage").GetString()!;
                if (!stage.Contains("unsupported", StringComparison.OrdinalIgnoreCase) &&
                    !stage.Contains("expired", StringComparison.OrdinalIgnoreCase) &&
                    !stage.Contains("unresolved", StringComparison.OrdinalIgnoreCase)) continue;
                var at = row.GetProperty("DecisionAtUtc").GetDateTimeOffset();
                if (uncertain is null || at < uncertain) uncertain = at;
            }
            if (uncertain is null) throw new InvalidDataException("Incomplete execution has no supported uncertainty boundary.");
        }
        return new(root.GetProperty("windowStart").GetDateTimeOffset(), root.GetProperty("windowEnd").GetDateTimeOffset(),
            root.GetProperty("contracts").GetInt32(), CanonicalSettings(root.GetProperty("settings")),
            root.GetProperty("inputCache").GetProperty("Key").GetString()!,
            result.CompletedPositions.ToArray(), uncertain, applicationSha);
    }

    internal static string CanonicalSettings(JsonElement settings)
    {
        // Archived Bank runners predate the explicit research-profile metadata.
        // Their default was displayed-size=true. Normalize ONLY those omitted
        // defaults; never compare paper-quantity research with strict execution.
        var node = JsonNode.Parse(settings.GetRawText())!.AsObject();
        if (node.ContainsKey("Dates"))
        {
            var displayed = node["RequireDisplayedFillSize"]?.GetValue<bool>() ?? true;
            var expected = displayed ? "DisplayedSizeResearch" : "RecordedSidesPaperQuantityResearch";
            var profile = node["ResearchProfile"]?.GetValue<string>() ?? expected;
            if (profile != expected) throw new InvalidDataException("Inconsistent execution research profile.");
            node["RequireDisplayedFillSize"] = displayed; node["ResearchProfile"] = profile;
        }
        return JsonSerializer.Serialize(node.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value));
    }

    internal sealed record Comparison(bool Supported, string Scope, DateTimeOffset Start, DateTimeOffset End,
        decimal Before, decimal After, decimal Difference, HistoricalReplayFill[] Removed,
        HistoricalReplayFill[] Replacements, HistoricalReplayFill[] MissedWinners,
        Change[] Changed, decimal RemovedLosses, decimal MissedWinnerNet, decimal ReplacementNet)
    {
        public int BeforePositions { get; init; }
        public int AfterPositions { get; init; }
        public int RetainedWinners { get; init; }
        // Identity-based Removed/MissedWinners remain intact for accounting.
        // A unique earlier same-opportunity winner is not a lost opportunity.
        public EarlierWinner[] EarlierWinnerReplacements { get; init; } = [];
        public HistoricalReplayFill[] UnmatchedWinners { get; init; } = [];
        // Keep strict identity counts above. A strategy-name change is not,
        // by itself, a missed winning move. Only uniquely overlapping same-
        // contract positions, with unchanged units and no extra entry capital,
        // may demonstrate that the original after-cost profit was preserved.
        public WinnerReplacement[] SameMoveWinnersPreserved { get; init; } = [];
        public WinnerReplacement[] ReducedSameMoveWinners { get; init; } = [];
        public HistoricalReplayFill[] UnresolvedWinningMoves { get; init; } = [];
        public int WinnersPreserved => RetainedWinners + EarlierWinnerReplacements.Length;
        public int ReducedSameEntryWinners => Changed.Count(c => c.Before.NetPnl > 0m && c.After.NetPnl < c.Before.NetPnl);
    }
    internal sealed record Change(HistoricalReplayFill Before, HistoricalReplayFill After, decimal Difference);
    internal sealed record EarlierWinner(HistoricalReplayFill Before, HistoricalReplayFill After)
    {
        public decimal Difference => After.NetPnl-Before.NetPnl;
    }
    internal sealed record WinnerReplacement(HistoricalReplayFill Before,HistoricalReplayFill After)
    {
        public decimal Difference=>After.NetPnl-Before.NetPnl;
        public decimal? EntryCapitalDifference=>After.OriginalEntryPremium*After.EntryUnits-Before.OriginalEntryPremium*Before.EntryUnits;
        public bool SameFinalExit=>Before.ExitAtUtc==After.ExitAtUtc;
    }

    internal static Comparison Compare(Window before, Window after)
    {
        if (before.Start != after.Start || before.End != after.End || before.Contracts != after.Contracts ||
            before.Settings != after.Settings || before.InputKey != after.InputKey)
            throw new InvalidDataException("Comparison inputs/settings/universe/window differ.");
        var end = new[] { before.End, before.UncertainFrom ?? before.End, after.UncertainFrom ?? after.End }.Min();
        var fullWindow = before.UncertainFrom is null && after.UncertainFrom is null;
        // Moving a boundary back can expose another crossing position. Iterate
        // until both inventories are flat, not two unequal closed-trade subsets.
        while (true)
        {
            var crossing = before.Positions.Concat(after.Positions)
                .Where(fill => fill.EntryAtUtc < end && (fullWindow ? fill.ExitAtUtc > end : fill.ExitAtUtc >= end))
                .Select(fill => (DateTimeOffset?)fill.EntryAtUtc).Min();
            if (crossing is null) break;
            end = crossing.Value;
        }
        var supported = before.Contracts > 0 && end > before.Start;
        var old = supported ? before.Positions.Where(fill => fullWindow ? fill.ExitAtUtc <= end : fill.ExitAtUtc < end).ToArray() : [];
        var next = supported ? after.Positions.Where(fill => fullWindow ? fill.ExitAtUtc <= end : fill.ExitAtUtc < end).ToArray() : [];
        string Key(HistoricalReplayFill fill) => fill.Symbol + "|" + fill.EntryAtUtc.UtcTicks;
        var oldByKey = old.ToDictionary(Key); var nextByKey = next.ToDictionary(Key);
        var removed = old.Where(fill => !nextByKey.ContainsKey(Key(fill))).ToArray();
        var replacements = next.Where(fill => !oldByKey.ContainsKey(Key(fill))).ToArray();
        var changed = old.Where(fill => nextByKey.TryGetValue(Key(fill), out var replacement) && fill != replacement)
            .Select(fill => new Change(fill, nextByKey[Key(fill)], nextByKey[Key(fill)].NetPnl - fill.NetPnl)).ToArray();
        var netBefore = old.Sum(fill => fill.NetPnl); var netAfter = next.Sum(fill => fill.NetPnl);
        var components = replacements.Sum(fill => fill.NetPnl) - removed.Sum(fill => fill.NetPnl) + changed.Sum(fill => fill.Difference);
        // C# decimal has finite precision: summing repeating weighted prices
        // in a different order can leave sub-paise aggregation residue. Keep
        // the original values, but reconcile to 12 fractional rupee digits,
        // ten orders of magnitude more precise than the reported currency.
        if (decimal.Round(netAfter - netBefore, 12) != decimal.Round(components, 12))
            throw new InvalidDataException("Replacement accounting does not reconcile to sub-paise precision.");
        var winners = removed.Where(fill => fill.NetPnl > 0m).ToArray();
        var possibleEarlier = winners.SelectMany(winner => replacements.Where(replacement =>
                replacement.Symbol == winner.Symbol && replacement.Strategy == winner.Strategy &&
                replacement.OriginalQuantity == winner.OriginalQuantity && replacement.EntryUnits == winner.EntryUnits &&
                replacement.EntryAtUtc < winner.EntryAtUtc && replacement.ExitAtUtc >= winner.EntryAtUtc &&
                replacement.NetPnl >= winner.NetPnl).Select(replacement => new EarlierWinner(winner,replacement))).ToArray();
        // Never assign one long-running candidate's profit to several baseline
        // winners, or choose an advantageous match from several possibilities.
        var earlier = possibleEarlier.Where(pair => possibleEarlier.Count(p => Key(p.Before)==Key(pair.Before))==1 &&
            possibleEarlier.Count(p => Key(p.After)==Key(pair.After))==1).ToArray();
        var overlaps=winners.SelectMany(w=>replacements.Where(n=>n.Symbol==w.Symbol &&
                n.EntryUnits==w.EntryUnits && n.OriginalQuantity==w.OriginalQuantity &&
                n.EntryAtUtc<=w.ExitAtUtc && n.ExitAtUtc>=w.EntryAtUtc)
            .Select(n=>new WinnerReplacement(w,n))).ToArray();
        var unique=overlaps.Where(p=>overlaps.Count(x=>Key(x.Before)==Key(p.Before))==1 &&
            overlaps.Count(x=>Key(x.After)==Key(p.After))==1).ToArray();
        var preserved=unique.Where(p=>p.After.NetPnl>=p.Before.NetPnl && p.Before.OriginalEntryPremium>0m &&
            p.After.OriginalEntryPremium>0m && p.EntryCapitalDifference<=0m).ToArray();
        var reduced=unique.Where(p=>p.After.NetPnl>0m && p.After.NetPnl<p.Before.NetPnl).ToArray();
        return new(supported, !supported ? "Unsupported" : fullWindow ? "CompletedModeledWindow" : "CommonCompletedPrefix",
            before.Start, end, netBefore, netAfter, netAfter-netBefore, removed, replacements, winners, changed,
            -removed.Where(fill => fill.NetPnl < 0m).Sum(fill => fill.NetPnl), winners.Sum(fill => fill.NetPnl),
            replacements.Sum(fill => fill.NetPnl))
        {
            BeforePositions = old.Length, AfterPositions = next.Length,
            RetainedWinners = old.Count(fill => fill.NetPnl > 0m &&
                nextByKey.TryGetValue(Key(fill), out var replacement) && replacement.NetPnl >= fill.NetPnl),
            EarlierWinnerReplacements = earlier,
            SameMoveWinnersPreserved=preserved,
            ReducedSameMoveWinners=reduced,
            UnresolvedWinningMoves=winners.Where(w=>!preserved.Any(p=>Key(p.Before)==Key(w)) &&
                !reduced.Any(p=>Key(p.Before)==Key(w))).ToArray(),
            UnmatchedWinners = winners.Where(w => !earlier.Any(pair => Key(pair.Before)==Key(w))).ToArray()
        };
    }
}
