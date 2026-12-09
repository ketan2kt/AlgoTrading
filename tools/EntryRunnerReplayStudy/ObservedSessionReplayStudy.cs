using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;

// Operator-only original-paper verification. This uses native as-observed
// versions/phase clocks, not final candles or the accepted trade list. Read
// outcomes only AFTER the independent simulation for financial reconciliation.
internal static class ObservedSessionReplayStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public static void AuditReplacementFills(string resultPath, string manifestPath, string ledgerPath, string quoteDirectory, string output)
    {
        if (File.Exists(output)) throw new IOException("Refusing to overwrite execution-support evidence.");
        using var report = JsonDocument.Parse(File.ReadAllText(resultPath));
        var result = report.RootElement.GetProperty("result").Deserialize<HistoricalReplayResult>(JsonOptions)!;
        var manifest = JsonSerializer.Deserialize<HistoricalFeedCaptureManifest>(File.ReadAllText(manifestPath), JsonOptions)!;
        var receipt = manifest.PolicyReceipt!;
        if (!receipt.ValidFor(manifest.Date)) throw new InvalidDataException("Invalid dated receipt.");
        using var ledger = JsonDocument.Parse(File.ReadAllText(ledgerPath));
        string Key(string symbol, DateTimeOffset at) => symbol + "|" + (at.UtcTicks / 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var original = ledger.RootElement.GetProperty("trades").EnumerateArray().Select(x => Key(x.GetProperty("symbol").GetString()!,
            x.GetProperty("openedAtUtc").GetDateTimeOffset())).ToHashSet(StringComparer.Ordinal);
        var replacements = result.Trades.Where(x => !original.Contains(Key(x.Symbol, x.EntryAtUtc))).ToArray();
        var checks = new List<object>(); var failures = 0;
        foreach (var market in new[] { "NIFTY", "SENSEX", "BANKNIFTY" })
        {
            var fills = replacements.Where(x => x.Symbol.StartsWith(market, StringComparison.Ordinal)).ToArray();
            if (fills.Length == 0) continue;
            var allowed = manifest.Instruments.Where(x => x.Market == market).Select(x => x.TradingSymbol).ToHashSet(StringComparer.Ordinal);
            var quotes = BankSessionReplayStudy.ReadQuotes(quoteDirectory, manifest.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), market, market, allowed);
            var entryAge = market == "SENSEX" ? receipt.Settings.SensexEntry.MaximumOptionAgeSeconds : receipt.Settings.NiftyAdmission.MaximumOptionQuoteAgeSeconds;
            var exitAge = market == "NIFTY" ? receipt.Settings.NiftyExits.MaximumOptionQuoteAgeSeconds : receipt.Settings.MarketExits.MaximumOptionAgeSeconds;
            foreach (var fill in fills)
            {
                Check(fill, true, entryAge); Check(fill, false, exitAge);
            }
            void Check(HistoricalReplayFill fill, bool buy, int maximumAge)
            {
                var at = buy ? fill.EntryAtUtc : fill.ExitAtUtc;
                var price = buy ? fill.EntryPrice : fill.ExitPrice;
                var ltp = !buy && market != "NIFTY" && fill.ExitReason != BankNiftyConfirmedTrail.ExitReason;
                var quote = quotes.Where(q => q.Symbol == fill.Symbol && q.AvailableAtUtc <= at &&
                        at - (q.SourceReceivedAtUtc ?? q.AvailableAtUtc) <= TimeSpan.FromSeconds(maximumAge) &&
                        (buy ? q.OfferPrice ?? q.LastPrice : ltp ? q.LastPrice : q.BidPrice ?? q.LastPrice) == price)
                    .MaxBy(q => q.AvailableAtUtc);
                if (quote is null) failures++;
                checks.Add(new { fill.Symbol, side = buy ? "Entry" : "Exit", at, price, fill.Quantity,
                    supported = quote is not null, source = quote?.Source, receivedAt = quote?.SourceReceivedAtUtc ?? quote?.AvailableAtUtc,
                    maximumAgeSeconds = maximumAge });
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(new { date = manifest.Date,
            scope = "Replacement entry/exit prices supported by an actual recorded side/LTP observation within the dated paper freshness budget. Not a live-liquidity or original-trade receipt certificate.",
            replacementPositions = replacements.Select(x => Key(x.Symbol, x.EntryAtUtc)).Distinct().Count(),
            failures, checks }, JsonOptions));
        Console.WriteLine($"Replacement quote support: {checks.Count} checks, {failures} failures.");
    }

    public static async Task RunAsync(string journal, string manifestPath, string ledgerPath,
        string policyRoot, string requestedBuild, string label, string output, string? counterfactualQuoteDirectory = null,
        string? onlyMarket = null, DateTimeOffset? windowEndUtc = null)
    {
        if (File.Exists(output)) throw new IOException("Refusing to overwrite a replay result.");
        var watch = Stopwatch.StartNew();
        var timings = new Dictionary<string, double>();
        var manifest = JsonSerializer.Deserialize<HistoricalFeedCaptureManifest>(File.ReadAllText(manifestPath), JsonOptions)
            ?? throw new InvalidDataException("Dated capture manifest missing.");
        var receipt = manifest.PolicyReceipt ?? throw new InvalidDataException("Pre-open policy receipt missing.");
        if (!receipt.ValidFor(manifest.Date)) throw new InvalidDataException("Pre-open policy receipt is invalid.");
        if (onlyMarket is not null and not ("nifty" or "sensex" or "bank-nifty"))
            throw new InvalidDataException("Unknown observed replay market.");
        var start = new DateTimeOffset(manifest.Date.ToDateTime(new TimeOnly(9, 15)), TimeSpan.FromHours(5.5));
        var end = windowEndUtc ?? start.AddMinutes(375);
        if (end <= start || end > start.AddMinutes(375) || (onlyMarket is null && windowEndUtc is not null))
            throw new InvalidDataException("Observed replay window is outside the dated session.");
        var partialWindow = end < start.AddMinutes(375);
        using var builds = new FileHistoricalPolicyBuildStore(TimeProvider.System, policyRoot);
        var useCurrentBuild = requestedBuild == "current" || requestedBuild.StartsWith("current:", StringComparison.Ordinal);
        var currentMarkets = requestedBuild == "current" ? new HashSet<string>(["NIFTY", "SENSEX", "BANKNIFTY"], StringComparer.Ordinal)
            : useCurrentBuild ? requestedBuild[8..].Split(',').ToHashSet(StringComparer.Ordinal) : [];
        if (currentMarkets.Any(x => x is not ("NIFTY" or "SENSEX" or "BANKNIFTY")))
            throw new InvalidDataException("Unknown current-policy market selector.");
        if (onlyMarket is not null)
            currentMarkets.IntersectWith([onlyMarket == "bank-nifty" ? "BANKNIFTY" : onlyMarket.ToUpperInvariant()]);
        var activeBuild = useCurrentBuild ? (await builds.CaptureCurrentAsync(default)).Id : requestedBuild;
        using var module = await builds.LoadAsync(activeBuild, default);
        using var originalModule = useCurrentBuild && (counterfactualQuoteDirectory is not null || currentMarkets.Count < 3)
            ? await builds.LoadAsync(receipt.BuildId, default) : null;
        if (label == "baseline" && activeBuild != receipt.BuildId)
            throw new InvalidDataException("Baseline must load the exact approved policy build that ran this session.");
        if (label == "baseline" && counterfactualQuoteDirectory is not null)
            throw new InvalidDataException("Original-policy verification cannot use counterfactual execution clocks.");
        var journalFiles = Directory.Exists(journal)
            ? Directory.GetFiles(journal, "*.ndjson*").Order(StringComparer.Ordinal).ToArray() : [journal];
        if (journalFiles.Length is 0 or > 10000 || journalFiles.Sum(p => new FileInfo(p).Length) > 8L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Observed input file exceeds its bounded scan allowance.");
        var frames = new List<ReplayInputFrame>();
        foreach (var path in journalFiles)
        {
            using var raw = File.OpenRead(path);
            using var zip = path.EndsWith(".gz", StringComparison.Ordinal) ? new GZipStream(raw, CompressionMode.Decompress) : null;
            using var reader = new StreamReader(zip is null ? raw : zip);
            while (reader.ReadLine() is { } line)
            {
                if (frames.Count >= 1500000 || line.Length > 8 * 1024 * 1024)
                    throw new InvalidDataException("Observed replay input limit exceeded.");
                using var header = JsonDocument.Parse(line);
                if (onlyMarket is not null && header.RootElement.GetProperty("Market").GetString() != onlyMarket) continue;
                if (partialWindow && header.RootElement.GetProperty("ObservedAtUtc").GetDateTimeOffset() > end) continue;
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(line, JsonOptions)
                    ?? throw new InvalidDataException("Empty observed input."));
            }
        }
        timings["journalLoadSeconds"] = watch.Elapsed.TotalSeconds;
        var policies = new Dictionary<string, IHistoricalReplayPortfolioPolicy>(StringComparer.Ordinal);
        var comparisonPolicies = new Dictionary<string, HistoricalEntryComparisonPolicy>(StringComparer.Ordinal);
        var entryDivergences = new List<object>();
        var entryAdmissionDivergences = new List<object>();
        var timelines = new List<HistoricalObservedInputTimeline>();
        var metadata = new List<object>();
        foreach (var (market, symbol) in new[] { ("nifty", "NIFTY"), ("sensex", "SENSEX"), ("bank-nifty", "BANKNIFTY") })
        {
            if (onlyMarket is not null && market != onlyMarket) continue;
            var began = watch.Elapsed;
            var selected = frames.Where(x => x.Market == market).ToArray();
            ReplayObservedInputReader.RequirePolicyBuild(selected, receipt.BuildId);
            var instruments = manifest.Instruments.Where(x => x.Market == symbol).ToArray();
            var future = instruments.FirstOrDefault(x => x.Type == InstrumentType.Future)?.TradingSymbol;
            var timeline = HistoricalObservedInputTimeline.BuildWithProgress(selected, symbol, future,
                (stage, count, ms) => Console.WriteLine($"{label} {market} {stage}: {count} observations, {ms}ms."));
            // Explicit prefixes are not full-session certificates. All chains,
            // references and build/config identities in that prefix must still
            // verify; only the intentionally absent end-of-day seal is allowed.
            var verifiedPrefix = partialWindow && timeline.Integrity.VerifiedObservations > 0 &&
                timeline.Integrity.UnsupportedObservations == 0 && timeline.Integrity.Issues.All(x =>
                    x == "Input journal is not sealed through its recorded tails; individual usable observations remain available.");
            if (!timeline.Integrity.SealedRecordedInputsIntact && !verifiedPrefix)
                throw new InvalidDataException($"{market}: original journal is incomplete: {string.Join("; ", timeline.Integrity.Issues.Take(5))}");
            var firstPrior = timeline.Evaluations.Select(x => x.CompletedBars
                    .Where(b => b.Symbol == symbol && b.OpenTimeUtc < start).OrderBy(b => b.OpenTimeUtc).LastOrDefault())
                .FirstOrDefault(x => x is not null)?.Close;
            var spotHead = selected.FirstOrDefault(x => x.Series == "spot-session" && x.Upserts.Count > 0)
                ?? throw new InvalidDataException($"{market}: native spot identity missing.");
            using var spot = JsonDocument.Parse(spotHead.Upserts[0].Json);
            var underlying = spot.RootElement.GetProperty("InstrumentId").GetGuid();
            var contracts = ReplayContractCoverage.Contracts(instruments);
            if (contracts.Length == 0) throw new InvalidDataException($"{market}: original contract universe missing.");
            var session = new HistoricalReplaySessionData(manifest.Date, symbol, [], [], start, end);
            var slice = new HistoricalReplayArchiveSlice(session, firstPrior, future, contracts, [])
            { UnderlyingInstrumentId = underlying, PriorSensexThesis = manifest.PriorSensexThesis };
            // The locally captured current build is this very pure Application
            // assembly. Avoid a redundant JSON round trip for that arm only;
            // archived original builds still use the approved isolated loader.
            policies[symbol] = currentMarkets.Contains(symbol)
                ? new HistoricalNormalPolicyFactory(receipt.Settings).Create(slice)
                : (originalModule ?? module).Create(receipt.Settings, slice);
            if (originalModule is not null && currentMarkets.Contains(symbol))
            {
                var comparison = new HistoricalEntryComparisonPolicy(symbol, originalModule.Create(receipt.Settings, slice), policies[symbol],
                    (at, index, before, after) =>
                    {
                        Console.WriteLine($"{label} {index}: entry path diverged at {at:O}.");
                        entryDivergences.Add(new { at, index, before, after });
                    }, (frame, pending, beforeAdmitted, afterAdmitted) =>
                    {
                        var revalidation = frame.Market.ObservedEvaluation?.RevalidationFor(symbol);
                        entryAdmissionDivergences.Add(new { symbol, pending, beforeAdmitted, afterAdmitted,
                            frame.Market.AvailableAtUtc, frame.Market.EvaluationAtUtc,
                            executionAt = frame.Market.ObservedEvaluation?.ExecutionAt(symbol, pending.Symbol, "Entry"),
                            revalidation, lastNativeBar = frame.Market.CompletedBars.LastOrDefault(b => b.Symbol == symbol) });
                    });
                policies[symbol] = comparison;
                comparisonPolicies[symbol] = comparison;
            }
            timelines.Add(timeline);
            metadata.Add(new { market, frames = selected.Length, contracts = contracts.Length, future,
                previousClose = firstPrior, underlying, evaluations = timeline.Evaluations.Count, timeline.Integrity });
            timings[market + "TimelineSeconds"] = (watch.Elapsed - began).TotalSeconds;
            Console.WriteLine($"{label} {market}: {selected.Length} frames, {timeline.Evaluations.Count} evaluations; timeline {timings[market + "TimelineSeconds"]:F2}s.");
        }
        var policy = new HistoricalMultiMarketPortfolioPolicy(policies);
        var observed = timelines.SelectMany(x => x.Evaluations)
            .Where(x => x.AvailableAtUtc >= start && x.AvailableAtUtc <= end).ToArray();
        var quotePaths = timelines.Select(x => x.Quotes).ToList();
        var counterfactualQuoteReceipts = new List<object>();
        if (counterfactualQuoteDirectory is not null)
        {
            var quoteLoad = watch.Elapsed;
            foreach (var symbol in new[] { "NIFTY", "SENSEX", "BANKNIFTY" })
            {
                if (!policies.ContainsKey(symbol)) continue;
                var allowed = manifest.Instruments.Where(x => x.Market == symbol).Select(x => x.TradingSymbol).ToHashSet(StringComparer.Ordinal);
                if (symbol == "SENSEX") allowed.Add(symbol);
                Console.WriteLine($"{label} {symbol}: loading recorded replacement-contract quotes.");
                var recordedQuotes = BankSessionReplayStudy.ReadQuotes(counterfactualQuoteDirectory,
                    manifest.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), symbol, symbol, allowed);
                if (symbol == "SENSEX")
                {
                    // Old sessions lack the new fill-time spot receipt. Join
                    // independently captured index ticks to every eligible
                    // execution clock, not just positions in the final ledger.
                    var ticks = recordedQuotes.Where(q => q.Symbol == symbol && q.SourceAtUtc.HasValue)
                        .OrderBy(q => q.AvailableAtUtc).ToArray();
                    var times = ticks.Select(q => q.AvailableAtUtc).ToArray();
                    SensexFillSpotSample AsOf(DateTimeOffset at)
                    {
                        var i = Array.BinarySearch(times, at);
                        i = i < 0 ? ~i - 1 : i;
                        while (i+1 < ticks.Length && times[i+1] <= at) i++;
                        HistoricalReplayQuote? best = null;
                        for (; i >= 0 && times[i] >= at.AddSeconds(-5); i--)
                        {
                            var q = ticks[i];
                            if (q.SourceAtUtc <= q.AvailableAtUtc && q.SourceAtUtc >= at.AddSeconds(-5) &&
                                (best is null || q.SourceAtUtc > best.SourceAtUtc)) best = q;
                        }
                        return new(best);
                    }
                    observed = observed.Select(o => o.Market != symbol || o.ExecutionClocks.Count == 0 ? o :
                        o with {ExecutionClocks = o.ExecutionClocks.Select(c => c.Kind == "Entry" && c.SensexSpot is null
                            ? c with {SensexSpot = AsOf(c.AtUtc)} : c).ToArray()}).ToArray();
                    quotePaths.Add(recordedQuotes.Where(q => q.Symbol != symbol).ToArray());
                }
                else quotePaths.Add(recordedQuotes);
                counterfactualQuoteReceipts.Add(new { symbol, receipt = ReplayStudyQuoteCache.LastReceipt });
                Console.WriteLine($"{label} {symbol}: {recordedQuotes.Length} recorded quotes; cache {ReplayStudyQuoteCache.LastReceipt?.Hit}; read {ReplayStudyQuoteCache.LastReceipt?.ReadSeconds:F2}s.");
            }
            // A changed policy must be able to request a different contract or
            // manage a replacement position. Fallback is limited to recorded
            // cycle completions, never an earlier guessed execution clock.
            // Exact original quote/clock phases retain their normal priority.
            // Preserve the verified original execution path until independent
            // old/new entry decisions actually diverge for this market. The
            // runner then enables alternate quotes/management for replacements.
            timings["counterfactualQuoteLoadSeconds"] = (watch.Elapsed - quoteLoad).TotalSeconds;
        }
        var quotes = HistoricalQuotePaths.Merge(quotePaths);
        var chains = timelines.SelectMany(x => x.OptionChains).ToArray();
        var exchanges = manifest.Instruments.ToDictionary(x => x.TradingSymbol, x => x.Exchange, StringComparer.Ordinal);
        var execution = SessionPolicyReceipt.ComparisonExecution with
        { ObservedPaperExecution = true, EntrySlippagePercent = 0m, ExitSlippagePercent = 0m, RequireDisplayedFillSize = false };
        var evidence = new List<HistoricalReplayEntryEvidence>();
        var samples = new List<HistoricalReplayTimingSample>();
        var timing = new HistoricalReplayTiming(sample =>
        {
            if (samples.Count < 128) samples.Add(sample);
            Console.WriteLine($"{label} {sample.Stage}: {sample.MarketTimeUtc:O}, {sample.ElapsedMs}ms, open {sample.OpenPositions}, fills {evidence.Count(x => x.Stage == "Entry filled")}; {sample.Totals}");
        });
        var replayBegan = watch.Elapsed;
        var result = HistoricalPortfolioReplay.Run([], quotes, policy, execution, start, end,
            chains, contractExchanges: exchanges, observedEvaluations: observed, entryEvidence: item =>
            { evidence.Add(item); if (item.Stage is "Entry filled" or "Admission rejected")
                Console.WriteLine($"{label} {item.Stage}: {item.Symbol} at {item.AtUtc:O}."); }, timing: timing,
            counterfactualMarket: counterfactualQuoteDirectory is null ? null : index => comparisonPolicies.TryGetValue(index, out var comparison) && comparison.Diverged);
        timing.Checkpoint("simulation-completed", end, open: 0);
        timings["simulationSeconds"] = (watch.Elapsed - replayBegan).TotalSeconds;
        Console.WriteLine($"{label}: {result.CompletedPositions.Count} closed, net {result.NetPnl:F2}; simulation {timings["simulationSeconds"]:F2}s.");

        // This is the first ledger read. It cannot supply entries or fills.
        using var ledger = JsonDocument.Parse(File.ReadAllText(ledgerPath));
        // Nifty's result row is written after its paper broker has filled.
        // Reconcile execution with the independently recorded fill-receipt
        // clock, preserving the later ledger-write clock in the evidence.
        // Outcomes are consulted here only, AFTER the simulation has ended.
        var terminalClocks = new Dictionary<Guid, DateTimeOffset>();
        foreach (var frame in frames.Where(x => x.Market == "nifty" && x.Series == "decision-events"))
        foreach (var value in frame.Upserts)
        {
            var receiptEvent = JsonSerializer.Deserialize<ReplayDecisionObservation>(value.Json, JsonOptions);
            if (receiptEvent is not { Phase: "PaperFill", Status: "Final" }) continue;
            using var outcome = JsonDocument.Parse(receiptEvent.EvidenceJson);
            if (outcome.RootElement.TryGetProperty("positionId", out var id))
                terminalClocks[id.GetGuid()] = receiptEvent.EngineAtUtc;
        }
        var actualReferenceClocks = new List<object>();
        var actual = ledger.RootElement.GetProperty("trades").EnumerateArray()
            .Where(t => t.GetProperty("closedAtUtc").ValueKind == JsonValueKind.String &&
                (onlyMarket is null || string.Equals(t.GetProperty("market").GetString(), onlyMarket, StringComparison.OrdinalIgnoreCase)) &&
                t.GetProperty("closedAtUtc").GetDateTimeOffset() <= end &&
                !t.GetProperty("strategy").GetString()!.StartsWith("Hero Zero|", StringComparison.Ordinal) &&
                !t.GetProperty("strategy").GetString()!.StartsWith("Expansion Pair|", StringComparison.Ordinal))
            .Select(t =>
            {
                var ledgerClosed = t.GetProperty("closedAtUtc").GetDateTimeOffset();
                var exitAt = ledgerClosed;
                // Nifty keys fills by signal; multi-market positions have no
                // signal ID and key the same receipt by their position/trade ID.
                var hasId = t.TryGetProperty("signalId", out var id) && id.ValueKind == JsonValueKind.String;
                if (!hasId) hasId = t.TryGetProperty("tradeId", out id) && id.ValueKind == JsonValueKind.String;
                if (hasId &&
                    Guid.TryParse(id.GetString(), out var signalId) && terminalClocks.TryGetValue(signalId, out var fillAt))
                {
                    if (fillAt > ledgerClosed || ledgerClosed - fillAt > TimeSpan.FromMinutes(1))
                        throw new InvalidDataException("Actual fill receipt and ledger-write clocks are inconsistent.");
                    exitAt = fillAt;
                    actualReferenceClocks.Add(new { signalId, executionAtUtc = fillAt, ledgerRecordedClosedAtUtc = ledgerClosed });
                }
                return new HistoricalActualTradeReference(t.GetProperty("symbol").GetString()!,
                t.GetProperty("openedAtUtc").GetDateTimeOffset(), exitAt,
                t.GetProperty("entryPrice").GetDecimal(), t.GetProperty("exitOrCurrentPrice").GetDecimal(),
                t.GetProperty("quantity").GetInt32(), t.GetProperty("grossPnl").GetDecimal(),
                t.GetProperty("costs").GetDecimal(), t.GetProperty("netRealisedPnl").GetDecimal());
            }).ToArray();
        var parity = HistoricalActualTradeParity.Evaluate(actual, result);
        timings["totalSeconds"] = watch.Elapsed.TotalSeconds;
        var journalHashes = journalFiles.Select(path =>
        {
            using var stream = File.OpenRead(path);
            return new { file = Path.GetFileName(path), sha256 = Convert.ToHexString(SHA256.HashData(stream)) };
        }).ToArray();
        File.WriteAllText(output, JsonSerializer.Serialize(new { label, date = manifest.Date,
            scope = counterfactualQuoteDirectory is null
                ? "Independent original-policy audit: exact pre-open configuration/build and recorded phase clocks/native revisions. Ledger read only after simulation; no seeded entries/fills."
                : "Anchored all-three entry-policy comparison: preserve the original captured execution path until independently evaluated old/new actionable entry decisions diverge in that market. Only then do recorded alternate-contract quotes permit replacement entries and management at cycle completion. Original acquired quote phases keep priority. Same settings/native revisions/poll opportunities; modeled paper fills/costs. Does not model a new one-second engineering timer.",
            onlyMarket, start, end, partialWindow,
            windowScope = partialWindow ? "Explicit independently started prefix; not a full-day certificate. Open or unsupported positions must not be counted as completed verified P&L." : "Dated session; sealed input integrity required.",
            policyBuild = activeBuild, capturedBuild = receipt.BuildId, currentMarkets, receipt.Fingerprint, journalHashes,
            engineVersion = HistoricalPortfolioReplay.EngineVersion, replayAssemblyMvid = typeof(HistoricalPortfolioReplay).Module.ModuleVersionId,
            timings, stageTimings = samples, metadata, execution, result, parity, actualReferenceClocks,
            counterfactualQuoteReceipts, entryDivergences, entryAdmissionDivergences, evidence }, JsonOptions));
        Console.WriteLine($"{label} financial baseline parity: {parity.Passed}; actual {parity.ActualNetPnl:F2}, replay {parity.ReplayNetPnl:F2}, differences {parity.Differences.Count}.");
    }
}
