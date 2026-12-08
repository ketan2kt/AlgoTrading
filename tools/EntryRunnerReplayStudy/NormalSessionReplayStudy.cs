using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Regime;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

// Offline, chronological Nifty/Sensex comparison. No recorded trade is seeded.
// Uses the same compiled entry, admission, risk and position policies in both arms.
internal static class NormalSessionReplayStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented=true };
    internal sealed record Settings(string ContractPrefix, DateOnly ContractExpiry, int LotSize,
        int Lots, bool RequireDisplayedFillSize = true,
        int MaximumQuoteAgeSeconds = 30, decimal EntrySlippagePercent = .0005m,
        decimal ExitSlippagePercent = .0005m);
    public static void Run(string directory, string day, string market, string label, string output, string? windowStart = null)
    {
        if (market is not ("nifty" or "sensex")) throw new ArgumentException("Unsupported market");
        var date = DateOnly.ParseExact(day, "yyyy-MM-dd");
        var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(9,15)), TimeSpan.FromHours(5.5));
        var replayStart = windowStart is null ? start : new DateTimeOffset(date.ToDateTime(TimeOnly.Parse(windowStart,System.Globalization.CultureInfo.InvariantCulture)),start.Offset);
        var symbol = market.ToUpperInvariant();
        var future = symbol + "-VOLUME-ONLY";
        using var charts = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"chart-inputs.json")));
        var chart = charts.RootElement.GetProperty(market);
        var history = chart.GetProperty("candles").EnumerateArray().Where(c=>c.GetProperty("isClosed").GetBoolean() &&
                ReplayStudySessionInputs.RegularSession(c.GetProperty("openTimeUtc").GetDateTimeOffset()))
            .Select(c=>new HistoricalReplayBar(c.GetProperty("openTimeUtc").GetDateTimeOffset(),60,
                c.GetProperty("open").GetDecimal(),c.GetProperty("high").GetDecimal(),
                c.GetProperty("low").GetDecimal(),c.GetProperty("close").GetDecimal()){Symbol=symbol})
            .OrderBy(b=>b.OpenTimeUtc).ToArray();
        var session = history.Where(b=>b.OpenTimeUtc>=start&&b.OpenTimeUtc<start.AddHours(6.25)).ToArray();
        var end = session[^1].AvailableAtUtc;
        var previousClose = history.Last(b=>b.OpenTimeUtc<start).Close;
        var volumeRows = chart.GetProperty("futuresVolume").EnumerateArray().Select(v=>v.Clone()).ToList();
        var volumeSupplement=Path.Combine(directory,$"{market}-futures-volume-supplement.json");
        if(File.Exists(volumeSupplement))
        {
            using var supplied=JsonDocument.Parse(File.ReadAllText(volumeSupplement));
            if(!supplied.RootElement.TryGetProperty("source",out var provenance)||string.IsNullOrWhiteSpace(provenance.GetString()))
                throw new InvalidDataException("Supplemental recorded volume requires source provenance.");
            volumeRows.AddRange(supplied.RootElement.GetProperty("futuresVolume").EnumerateArray().Select(v=>v.Clone()));
        }
        var volumes = volumeRows.Where(v=>v.GetProperty("isClosed").GetBoolean())
            .Select(v=>new SensexFutureVolumeBar(v.GetProperty("openTimeUtc").GetDateTimeOffset(),v.GetProperty("volume").GetInt64()))
            .Where(v=>v.OpenTimeUtc>=start&&v.OpenTimeUtc<end).GroupBy(v=>v.OpenTimeUtc)
            .Select(g=>g.Select(v=>v.Volume).Distinct().Count()==1?g.First():throw new InvalidDataException("Conflicting recorded volume at "+g.Key))
            .OrderBy(v=>v.OpenTimeUtc).ToArray();
        if(volumes.Length<2)throw new InvalidDataException("Recorded futures volume is missing; a zero-trade run cannot validate entry selection.");
        // Same explicitly supplied metadata as the existing recorded-entry study;
        // these cache symbols use NOV, not the weekly N23 spelling.
        var settingsFile = Path.Combine(directory, $"{market}-{day}-study-settings.json");
        var settings = File.Exists(settingsFile)
            ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile))!
            : new Settings(market=="sensex" ? "SENSEX26N19" : date.Day<=13 ? "NIFTY26N17" : "NIFTY26NOV",
                new DateOnly(2026,11,market=="sensex" ? 19 : date.Day<=13 ? 17 : 23), market=="nifty" ? 65 : 20,
                market=="nifty" ? 10 : 5);
        if (settings.ContractExpiry < date || settings.LotSize <= 0 || settings.Lots <= 0 ||
            string.IsNullOrWhiteSpace(settings.ContractPrefix))
            throw new InvalidDataException("Supply valid dated contract metadata; expired defaults cannot validate a session.");
        var expiry = settings.ContractExpiry;
        var prefix = settings.ContractPrefix;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var quotes = BankSessionReplayStudy.ReadQuotes(directory,day,prefix,symbol);
        var loadSeconds = watch.Elapsed.TotalSeconds;
        var lotSize = settings.LotSize;
        var lots = settings.Lots;
        // The catalog is inferred from observations, not an independently saved
        // pre-open instrument master. Never borrow later observations for it.
        var universeAt = replayStart;
        var contracts = quotes.Where(q=>q.Symbol.StartsWith(prefix,StringComparison.Ordinal)&&q.AvailableAtUtc<=universeAt)
            .Select(q=>q.Symbol).Distinct().Select(s=>new NiftyOptionContractCandidate(Guid.Empty,s,
                s.EndsWith("CE",StringComparison.Ordinal)?InstrumentType.CallOption:InstrumentType.PutOption,
                expiry,decimal.Parse(s[prefix.Length..^2],System.Globalization.CultureInfo.InvariantCulture),lotSize,.05m)).ToArray();
        var admission = new NiftyOptionAdmissionSettings(true,1.5m,500m,100m,100m,10m,1m,8,5000m,200000m,1500m,
            new(9,15),new(15,0),new(15,15),settings.MaximumQuoteAgeSeconds,settings.MaximumQuoteAgeSeconds,true,.35m,1m,.60m,false);
        IHistoricalReplayPortfolioPolicy CreateEntry() => market=="nifty"
            ? new HistoricalNiftySignalPolicy(Guid.Empty,symbol,future,date,previousClose,new(9,30),4,2,60,lots,
                contracts,new(),new MarketRegimeEngine(new()),IndexStrategyPortfolio.Create(new(){EnforceDailyTradeLimits=false},new()),admission)
            : new HistoricalSensexSignalPolicy(Guid.Empty,date,future,new(new(9,15),new(15,0),new(15,15),lots,60,10m,30),contracts);
        var volumeEntry = new VolumeOnlyEntry(CreateEntry(),CreateEntry(), future, volumes);
        IHistoricalReplayPortfolioPolicy policy = market=="nifty"
            ? new HistoricalNiftyPositionPolicy(volumeEntry,new(new(15,15),true,true,true,true,.60m,true,.55m,3,true,.80m,settings.MaximumQuoteAgeSeconds,settings.MaximumQuoteAgeSeconds,60,true),
                ticks:contracts.ToDictionary(c=>c.TradingSymbol,c=>c.TickSize))
            : new HistoricalMarketOptionPositionPolicy(volumeEntry,market,symbol,new(new(15,15),true,true,true,.55m,3,true,.80m,30,30,60,true),contracts);
        var parameters = new HistoricalReplayParameters(.10m,.10m,settings.EntrySlippagePercent,settings.ExitSlippagePercent,375,0)
            {RequireDisplayedFillSize=settings.RequireDisplayedFillSize,AllowModeledHistoricalCosts=true};
        typeof(HistoricalReplayParameters).GetProperty("AllowObservedBackupBooks",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(parameters,true);
        var evidence = new List<HistoricalReplayEntryEvidence>();
        watch.Restart();
        var result = HistoricalPortfolioReplay.Run(history.Where(b=>b.OpenTimeUtc>=start.AddDays(-5)&&b.AvailableAtUtc<=end).ToArray(),
            quotes,policy,parameters,replayStart,end,exchangeCode:market=="sensex"?"BSE":"NSE",entryEvidence:evidence.Add,stopOnExecutionUncertainty:true);
        var supported = contracts.Length>0&&result.MissingEntryQuoteCount==0&&result.MissingExitQuoteCount==0&&result.UnsupportedPartialCount==0;
        File.WriteAllText(output,JsonSerializer.Serialize(new{market,date,label,windowStart=replayStart,windowEnd=end,
            scope="Chronological shared entry/admission/risk/exit comparison, not actual-ledger parity. Native spot candles and recorded futures volume; volume-only compatibility projection never used as futures prices or execution data. Original settings/prior Sensex thesis unavailable: same explicit configuration and neutral prior thesis in both arms. Opening-observed contract universe. Modeled costs/slippage, observed primary/backup books. Halt on uncertain execution; incomplete positions are not verified P&L.",
            applicationSha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(HistoricalPortfolioReplay).Assembly.Location))),
            contracts=contracts.Length,quotes=quotes.Length,volumeBars=volumes.Length,loadSeconds,replaySeconds=watch.Elapsed.TotalSeconds,
            inputCache=ReplayStudyQuoteCache.LastReceipt,settings,
            volumeEntry.PriceIndependenceChecks,volumeEntry.Outcomes,
            status=contracts.Length==0?"UnsupportedOpeningUniverse":supported?"ModeledWindowCompleted":"IncompleteExecution",
            comparableModeledNet=supported?(decimal?)result.NetPnl:null,result,evidence,policy.ConfigurationManifest},JsonOptions));
        Console.WriteLine($"{label} {day} {market}: {contracts.Length} contracts, {result.CompletedPositions.Count} closed, net {result.NetPnl:F2}, missing entry {result.MissingEntryQuoteCount}, exit {result.MissingExitQuoteCount}; load {loadSeconds:F1}s replay {watch.Elapsed.TotalSeconds:F1}s");
    }

    // Existing entry APIs take bars, although these two policies consume only
    // futures timestamp + volume. Project the real volume INSIDE the entry adapter,
    // never into the engine/position-policy price history. Check every decision's
    // invariance to unused OHLC so a future consumer change fails this study loudly.
    private sealed class VolumeOnlyEntry(IHistoricalReplayPortfolioPolicy inner,IHistoricalReplayPortfolioPolicy shadow,string future,
        SensexFutureVolumeBar[] volumes) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => inner.CodeVersion+"/offline-recorded-volume-v1";
        public string ConfigurationManifest => inner.ConfigurationManifest;
        public bool ProductionPolicyParityVerified => false;
        public int PriceIndependenceChecks {get;private set;}
        public Dictionary<string,int> Outcomes {get;} = new();
        private HistoricalReplayPortfolioFrame Project(HistoricalReplayPortfolioFrame frame, decimal unusedPrice) => frame with
        {
            Market = frame.Market with { CompletedBars = frame.Market.CompletedBars.Concat(volumes
                .Where(v=>v.OpenTimeUtc.AddMinutes(1)<=frame.Market.AvailableAtUtc)
                .Select(v=>new HistoricalReplayBar(v.OpenTimeUtc,60,unusedPrice,unusedPrice,unusedPrice,unusedPrice)
                {Symbol=future,Volume=v.Volume,Source="VolumeOnlyEntryProjection_NotPriceHistory"})).ToArray() }
        };
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
        {
            // Both real policies only select entries at a newly completed spot
            // candle. Avoid volume projections on every option-price event.
            if(frame.Market.CompletedBars.Count==0 || frame.Market.CompletedBars[^1].AvailableAtUtc!=frame.Market.AvailableAtUtc) return [];
            var projected=Project(frame,0m);
            var detailed = (inner as HistoricalSensexSignalPolicy)?.EvaluateDetailed(projected);
            var candidates=detailed?.Candidates ?? inner.Evaluate(projected);
            // Independent instances are essential for opportunity/thesis state:
            // evaluating one instance twice is not an input-invariance test.
            var alternate=shadow.Evaluate(Project(frame,12345m));
            if(JsonSerializer.Serialize(candidates)!=JsonSerializer.Serialize(alternate))
                throw new InvalidOperationException("The entry policy consumed unavailable futures OHLC; volume-only comparison is unsupported.");
            PriceIndependenceChecks++;
            if(detailed is not null)
            {
                var outcome=detailed.Outcome;
                Outcomes[outcome]=Outcomes.GetValueOrDefault(outcome)+1;
            }
            return candidates;
        }
        public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame,
            HistoricalReplayCandidate pending,HistoricalReplayQuote quote)
        {
            var admitted = inner.AssessDeferredEntry(Project(frame,0m),pending,quote);
            // Sensex quote admission can arm a cross-strike retry hold. Advance
            // both independent instances before comparing the next minute.
            if (inner is HistoricalSensexSignalPolicy)
            {
                var other = shadow.AssessDeferredEntry(Project(frame,12345m),pending,quote);
                if (JsonSerializer.Serialize(admitted) != JsonSerializer.Serialize(other))
                    throw new InvalidOperationException("Sensex admission consumed unavailable futures OHLC.");
            }
            return admitted;
        }
    }
}
