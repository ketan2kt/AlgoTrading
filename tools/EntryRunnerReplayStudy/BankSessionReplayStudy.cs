using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Application.Strategies;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Broker;

// Offline chronological comparison using the real Bank Nifty signal, admission,
// contract selector and position policies, not the original day's entries.
internal static class BankSessionReplayStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public sealed record Settings(string[] Dates, string ContractPrefix, DateOnly ContractExpiry,
        int LotSize, int Lots, decimal TickSize, decimal StopPercent);

    public static void Signals(string directory,string date,string output)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"chart-inputs.json")));
        var history=doc.RootElement.GetProperty("bank-nifty").GetProperty("candles").EnumerateArray()
            .Where(c=>c.GetProperty("isClosed").GetBoolean() && ReplayStudySessionInputs.RegularSession(c.GetProperty("openTimeUtc").GetDateTimeOffset())).Select(c=>new StrategyPriceBar(c.GetProperty("openTimeUtc").GetDateTimeOffset(),
                c.GetProperty("open").GetDecimal(),c.GetProperty("high").GetDecimal(),c.GetProperty("low").GetDecimal(),c.GetProperty("close").GetDecimal()))
            .OrderBy(b=>b.OpenTimeUtc).ToArray();
        var day=DateOnly.ParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture);
        DateOnly Day(StrategyPriceBar b)=>DateOnly.FromDateTime(b.OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var all=history.Where(b=>Day(b)==day).ToArray();
        var previous=history.Where(b=>Day(b)<day).GroupBy(Day).OrderByDescending(g=>g.Key).FirstOrDefault()?.ToArray() ?? [];
        var rows=new List<object>();
        for(var count=12;count<=all.Length;count++)
        {
            var bars=all.Take(count).ToArray();
            var recent=bars.TakeLast(21).ToArray();
            var closes=bars.Select(b=>b.Close).ToArray();
            var fast=TechnicalIndicators.ExponentialMovingAverage(closes,9);
            var slow=TechnicalIndicators.ExponentialMovingAverage(closes,Math.Min(21,closes.Length));
            var a=recent.TakeLast(15).ToArray();
            var atr=a.Skip(1).Select((b,i)=>Math.Max(b.High-b.Low,Math.Max(Math.Abs(b.High-a[i].Close),Math.Abs(b.Low-a[i].Close)))).Average();
            var candles=bars.Select(b=>new Candle(new Guid(unchecked((int)(b.OpenTimeUtc.UtcTicks/TimeSpan.TicksPerMinute)),0,0,0,0,0,0,0,0,0,1),Guid.Empty,b.OpenTimeUtc,60,b.Open,b.High,b.Low,b.Close,0,"OfflineNative",null)).ToArray();
            var primary=IndexMomentumBreakoutPolicy.EvaluateBankNifty(candles);
            var current=BankNiftyEntrySelectionPolicy.Evaluate(candles);
            var early=EarlyContinuationEntryPolicy.Evaluate(bars);
            var context=SharedMarketContextPolicy.Analyze(bars,60);
            var earlyAuctionRejection=early.Direction is {} earlySide
                ? BankNiftyFailedAuctionPolicy.Rejection(bars,earlySide,60) : null;
            var old=IndexMomentumBreakoutPolicy.Evaluate(candles);
            var gate=current.Direction is {} direction?BankIndexPreQuoteGatePolicy.Evaluate(bars,previous,direction,atr,bars.Take(3).Max(b=>b.High),bars.Take(3).Min(b=>b.Low)):null;
            var structure=current.Direction is {} side?BankNiftyEntryStructurePolicy.Evaluate(bars,side,atr,60,
                bars[^1].OpenTimeUtc.AddMinutes(1),entryRoute:current.EntryRoute):null;
            rows.Add(new{at=bars[^1].OpenTimeUtc.AddMinutes(1),fast,slow,atr,current,primary,early,
                earlyAuctionRejection,context,old,gate,structure,
                chop=MiddayChopConfirmationPolicy.EvaluateObservedPath(bars,current.Direction??Direction.Buy,60)});
        }
        File.WriteAllText(output,JsonSerializer.Serialize(rows,JsonOptions));
    }

    public static void Run(string directory, string label, string output, string? onlyDate = null, string? windowStart = null, string? windowEnd = null,
        bool paperQuantityResearch = false)
    {
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(directory,"bank-study-settings.json")))!;
        using var charts = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"chart-inputs.json")));
        var allBars = charts.RootElement.GetProperty("bank-nifty").GetProperty("candles").EnumerateArray()
            .Where(c => c.GetProperty("isClosed").GetBoolean() && ReplayStudySessionInputs.RegularSession(c.GetProperty("openTimeUtc").GetDateTimeOffset())).Select(c => new HistoricalReplayBar(
                c.GetProperty("openTimeUtc").GetDateTimeOffset(),60,c.GetProperty("open").GetDecimal(),
                c.GetProperty("high").GetDecimal(),c.GetProperty("low").GetDecimal(),c.GetProperty("close").GetDecimal())
                {Symbol="BANKNIFTY"}).OrderBy(b=>b.OpenTimeUtc).ToArray();
        var reports = new List<object>();
        foreach(var day in settings.Dates.Where(d=>onlyDate is null||d==onlyDate))
        {
            var date = DateOnly.ParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture);
            var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(9,15)),TimeSpan.FromHours(5.5));
            var replayStart=windowStart is null?start:new DateTimeOffset(date.ToDateTime(TimeOnly.Parse(windowStart,CultureInfo.InvariantCulture)),start.Offset);
            var requestedEnd=windowEnd is null?start.AddHours(6.25):new DateTimeOffset(date.ToDateTime(TimeOnly.Parse(windowEnd,CultureInfo.InvariantCulture)),start.Offset);
            var session = allBars.Where(b=>b.OpenTimeUtc>=start&&b.OpenTimeUtc<requestedEnd).ToArray();
            if(session.Length<12)continue;
            var loadWatch=System.Diagnostics.Stopwatch.StartNew();
            var quotes=ReadQuotes(directory,day,settings.ContractPrefix);
            var loadSeconds=loadWatch.Elapsed.TotalSeconds;
            // Do not use an instrument first observed later in the day to define
            // the opening universe. Missing opening instruments remain missing.
            var contracts=quotes.Where(q=>q.Symbol.StartsWith(settings.ContractPrefix,StringComparison.Ordinal)&&q.AvailableAtUtc<=replayStart)
                .Select(q=>q.Symbol).Distinct().Select(symbol=>new NiftyOptionContractCandidate(Guid.Empty,symbol,
                    symbol.EndsWith("CE",StringComparison.Ordinal)?InstrumentType.CallOption:InstrumentType.PutOption,
                    settings.ContractExpiry,decimal.Parse(symbol[settings.ContractPrefix.Length..^2],CultureInfo.InvariantCulture),
                    settings.LotSize,settings.TickSize)).ToArray();
            var bars=allBars.Where(b=>b.OpenTimeUtc>=start.AddDays(-4)&&b.AvailableAtUtc<=session[^1].AvailableAtUtc).ToArray();
            var entry=new HistoricalBankNiftySignalPolicy(Guid.Empty,date,60,new TimeOnly(9,15),new TimeOnly(15,0),
                settings.Lots,contracts,settings.StopPercent,30,new TimeOnly(15,15));
            var policy=new HistoricalMarketOptionPositionPolicy(entry,"bank-nifty","BANKNIFTY",
                new(new TimeOnly(15,15),true,true,true,.55m,3,true,.80m,30,5,60,true),contracts);
            var parameters=new HistoricalReplayParameters(.10m,.10m,.0005m,.0005m,375,0)
                {RequireDisplayedFillSize=!paperQuantityResearch,AllowModeledHistoricalCosts=true};
            typeof(HistoricalReplayParameters).GetProperty("AllowObservedBackupBooks",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(parameters,true);
            var evidence=new List<HistoricalReplayEntryEvidence>();
            var began=System.Diagnostics.Stopwatch.StartNew();
            var result=HistoricalPortfolioReplay.Run(bars,quotes,policy,parameters,replayStart,session[^1].AvailableAtUtc,
                exchangeCode:"NSE",entryEvidence:evidence.Add,stopOnExecutionUncertainty:true);
            var complete = contracts.Length > 0 && result.MissingEntryQuoteCount == 0 &&
                result.MissingExitQuoteCount == 0 && result.UnsupportedPartialCount == 0;
            reports.Add(new{date,label,settings=new {settings.Dates,settings.ContractPrefix,settings.ContractExpiry,
                    settings.LotSize,settings.Lots,settings.TickSize,settings.StopPercent,
                    RequireDisplayedFillSize=parameters.RequireDisplayedFillSize,
                    ResearchProfile=paperQuantityResearch?"RecordedSidesPaperQuantityResearch":"DisplayedSizeResearch"},contracts=contracts.Length,quotes=quotes.Length,
                windowStart=replayStart,windowEnd=session[^1].AvailableAtUtc,
                status=contracts.Length==0?"UnsupportedOpeningUniverse":complete?"ModeledWindowCompleted":"IncompleteExecution",
                comparableModeledNet=complete?(decimal?)result.NetPnl:null,elapsedSeconds=began.Elapsed.TotalSeconds,
                loadSeconds,inputCache=ReplayStudyQuoteCache.LastReceipt,
                result,evidence,policy.CodeVersion});
            Console.WriteLine($"{label} {date}: {result.CompletedPositions.Count} closed, net {result.NetPnl:F2}, missing entry {result.MissingEntryQuoteCount}, exit {result.MissingExitQuoteCount}, {began.Elapsed.TotalSeconds:F1}s");
            File.WriteAllText(output,JsonSerializer.Serialize(new{label,
                applicationSha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(HistoricalPortfolioReplay).Assembly.Location))),
                scope=paperQuantityResearch
                    ?"Offline recorded-side paper-quantity RESEARCH ONLY. Prices still require dated available quotes, but displayed size is NOT proof of execution for the configured quantity. Existing modeled slippage/costs and bid/offer conventions apply; this is NOT actual paper-ledger parity, original clock/input fidelity, a live-fill certificate or replacement for the default displayed-size profile. No missing prices or depth quantities are invented."
                    :"Offline native-chart Bank Nifty chronological policy replay. Opening-observed contract universe with explicitly supplied expiry/lot metadata, no original trade candidates, same modeled costs/slippage and assisted backup books. Missing OI receipts are reported unavailable by the existing policy, not synthesized. Configuration/inputs are not certified to match the original engine; compare arms, not actual ledger parity. Stop on execution uncertainty, not verified full-session P&L.",reports},JsonOptions));
        }
    }

    internal static HistoricalReplayQuote[] ReadQuotes(string directory,string date,string prefix, string underlying = "BANKNIFTY",
        IReadOnlySet<string>? selectedSymbols = null)
        => ReplayStudyQuoteCache.Read(directory, date, prefix, underlying, selectedSymbols,
            () => ReadRawQuotes(directory, date, prefix, underlying, selectedSymbols));

    private static HistoricalReplayQuote[] ReadRawQuotes(string directory,string date,string prefix, string underlying,
        IReadOnlySet<string>? selectedSymbols)
    {
        var quotes=new List<HistoricalReplayQuote>();
        var receiptIds = new HashSet<Guid>();
        foreach(var file in Directory.GetFiles(directory,date+"-*.ndjson.gz").Order())
        {
            using var zip=new GZipStream(File.OpenRead(file),CompressionMode.Decompress);
            using var reader=new StreamReader(zip);
            while(reader.ReadLine() is {} line)
            {
                if(string.IsNullOrWhiteSpace(line))continue;
                // The parsed trading symbol below has an O(1) set lookup.
                // Scanning hundreds of selected symbols against every raw row
                // makes a full-universe, three-market comparison quadratic.
                // This cheap market prefilter cannot exclude a row accepted by
                // the existing prefix/underlying contract check below.
                if(!line.Contains(prefix,StringComparison.Ordinal) && !line.Contains(underlying,StringComparison.Ordinal))continue;
                using var doc=JsonDocument.Parse(line);
                if(!doc.RootElement.TryGetProperty("Observation",out var o)||o.ValueKind!=JsonValueKind.Object)continue;
                var symbol=o.GetProperty("Request").GetProperty("TradingSymbol").GetString()!;
                if(selectedSymbols is not null && !selectedSymbols.Contains(symbol))continue;
                if(symbol!=underlying&&(!symbol.StartsWith(prefix,StringComparison.Ordinal)||
                    !(symbol.EndsWith("CE",StringComparison.Ordinal)||symbol.EndsWith("PE",StringComparison.Ordinal))))continue;
                var source=o.GetProperty("Source").GetString()!;
                if(source is not ("GrowwFeedSample" or "UpstoxSnapshot" or "GrowwQuoteReceipt"))continue;
                var observation = o.Deserialize<HistoricalQuoteObservation>()
                    ?? throw new InvalidDataException("Invalid recorded quote observation.");
                if (source == HistoricalQuoteObservation.GrowwQuoteReceipt && !receiptIds.Add(observation.Id)) continue;
                if (source == HistoricalQuoteObservation.UpstoxSnapshot && !HistoricalQuoteProjection.IsValidBackup(observation)) continue;
                var at=o.GetProperty("ReceivedAtUtc").GetDateTimeOffset();
                var q=o.GetProperty("Quote");
                decimal? Number(string k)=>q.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number?v.GetDecimal():null;
                DateTimeOffset? Stamp(string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetDateTimeOffset():null;
                var projected = HistoricalQuoteProjection.ToReplay(observation, symbol);
                var sourceAt = projected.SourceAtUtc;
                if (sourceAt is null) continue;
                if(Number("LastPrice") is not >0||sourceAt>at||Stamp("DepthSourceAtUtc")>at||
                    Number("BidPrice") is <=0||Number("OfferPrice") is <=0||
                    Number("BidPrice") is {} bid&&Number("OfferPrice") is {} ask&&bid>ask)continue;
                quotes.Add(projected);
            }
        }
        return quotes.DistinctBy(q=>(q.Symbol,q.AvailableAtUtc,q.Source)).OrderBy(q=>q,HistoricalQuoteOrderComparer.Instance).ToArray();
    }
}
