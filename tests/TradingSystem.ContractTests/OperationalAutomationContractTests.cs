using TradingSystem.Application.Diagnostics;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class OperationalAutomationContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MiddayWatchExplainsWhyNoTradeHasOccurred()
    {
        var source = Report(new DailyTradingDiagnosticsSummary(
            18, 0, 18, new Dictionary<string, int> { ["EntryTimingRejected"] = 12, ["NoSignal"] = 6 },
            0, 0, 0, 0, 0m, 0m, 0m, Now.AddHours(-2), Now, Now));

        var result = OperationalAutomationService.BuildReport(
            new("NoTradeWatch:1200", new TimeOnly(12, 0)), source, true, null, Now);

        Assert.Equal("Attention", result.Status);
        Assert.True(result.ActionRequired);
        Assert.Equal("EntryTimingRejected", result.Metrics["dominantOutcome"]);
    }

    [Fact]
    public void EarlyWatchDoesNotEscalateAValidObservationWindow()
    {
        var source = Report(new DailyTradingDiagnosticsSummary(
            4, 0, 4, new Dictionary<string, int> { ["NoSignal"] = 4 },
            0, 0, 0, 0, 0m, 0m, 0m, Now.AddMinutes(-20), Now, Now));

        var result = OperationalAutomationService.BuildReport(
            new("NoTradeWatch:1030", new TimeOnly(10, 30)), source, true, null, Now);

        Assert.Equal("Observe", result.Status);
        Assert.False(result.ActionRequired);
    }

    [Fact]
    public void HeroZeroAuditDoesNotMasqueradeAsRegularNiftyEvaluation()
    {
        var source = Report(new DailyTradingDiagnosticsSummary(
            57, 0, 57, new Dictionary<string, int> { ["HeroZero:Waiting for confirmation"] = 57 },
            0, 0, 0, 0, 0m, 0m, 0m, Now.AddHours(-2), Now, Now));

        var result = OperationalAutomationService.BuildReport(
            new("NoTradeWatch:1200", new TimeOnly(12, 0)), source, true, null, Now);

        Assert.Equal("Attention", result.Status);
        Assert.True(result.ActionRequired);
        Assert.Equal("0", result.Metrics["regularEvaluations"]);
        Assert.Contains("No Nifty regular-strategy evaluation", result.Headline);
    }

    [Fact]
    public void ReadinessReportsAuthenticationFailureWithoutExposingASecret()
    {
        var result = OperationalAutomationService.BuildReport(
            new("Readiness", new TimeOnly(9, 5)), Report(EmptySummary()),
            false, "GrowwApiException", Now);

        Assert.Equal("Attention", result.Status);
        Assert.True(result.ActionRequired);
        Assert.Contains(result.Findings, value => value.Contains("GrowwApiException"));
        Assert.DoesNotContain(result.Findings, value => value.Contains("token-value"));
    }

    [Fact]
    public void SensexAuditUsesFullDayPositionLinksButNeverCreditsAnotherTrade()
    {
        var id = Guid.NewGuid();
        var missing = Guid.NewGuid();
        TradingSystem.Domain.Trading.MarketStrategyAudit Receipt(string market, string outcome, string json) =>
            new(Guid.NewGuid(), market, Guid.NewGuid(), Now, outcome, 1m, json);
        var valid = Receipt("sensex", "TradeResearchLink:v2", $"{{\"positionId\":\"{id}\"}}");
        var other = $"{{\"positionId\":\"{missing}\"}}";
        var links = EfDailyTradingDiagnosticsReader.SensexResearchLinks(
            new[] { valid, Receipt("sensex", "TradeResearchLink:v2", "{"),
                Receipt("nifty", "TradeResearchLink:v2", other) }
                .Concat(Enumerable.Repeat(Receipt("sensex", "PaperPositionOpened", other), 501)));
        Assert.Equal(id, Assert.Single(links));
        DailyTradingTrade Position(Guid key) =>
            new("SENSEX", "MarketPaperPosition", key, null, "SENSEX26OCTCE", "Core", "Buy", 200,
                100m, 110m, Now.AddHours(-1), Now, "Closed", "TargetHit", 2000m, 100m, 1900m,
                2000m, Now, 0m, Now) { HasPositionResearchLink = links.Contains(key) };
        var report = Report(EmptySummary() with { CompletedTradeCount = 2 }, [Position(id), Position(missing)]);
        var result = OperationalAutomationService.BuildReport(
            new("TelemetryAudit", new TimeOnly(16, 5)), report, true, null, Now);
        Assert.Equal("1", result.Metrics["unlinkedTrades"]);
        Assert.Null(report.Trades[0].SignalId);
    }

    [Fact]
    public void TelemetryAuditFlagsCompletedTradeWithoutProfitPathOrSignalLink()
    {
        var trade = new DailyTradingTrade("SENSEX", "MarketPaperPosition", Guid.NewGuid(), null,
            "SENSEX26OCTCE", "Core", "Buy", 200, 100m, 110m, Now.AddHours(-1), Now,
            "Target hit", "Target hit", 2_000m, 100m, 1_900m, null, null, null, null);
        var source = Report(EmptySummary() with { CompletedTradeCount = 1 }, [trade]);

        var result = OperationalAutomationService.BuildReport(
            new("TelemetryAudit", new TimeOnly(16, 5)), source, true, null, Now);

        Assert.Equal("Attention", result.Status);
        Assert.True(result.ActionRequired);
        Assert.Equal("1", result.Metrics["missingProfitPaths"]);
        Assert.Equal("1", result.Metrics["unlinkedTrades"]);
    }

    private static DailyTradingDiagnosticsReport Report(
        DailyTradingDiagnosticsSummary summary,
        IReadOnlyList<DailyTradingTrade>? trades = null) =>
        new(new DateOnly(2026, 10, 22), "NIFTY", Now, summary, [], [], trades ?? [], [], []);

    [Fact]
    public void SpecialtyTradesCannotMaskMissingRegularEngineEvidence()
    {
        var source = Report(EmptySummary() with { DecisionCount = 10, CompletedTradeCount = 2 }) with
        {
            TelemetryWarnings = ["Missing normal-engine evidence for NIFTY; specialty activity is not regular evaluation."]
        };
        var result = OperationalAutomationService.BuildReport(
            new("NoTradeWatch:1200", new TimeOnly(12, 0)), source, true, null, Now);
        Assert.Equal("Critical", result.Status);
        Assert.True(result.ActionRequired);
    }

    private static DailyTradingDiagnosticsSummary EmptySummary() =>
        new(0, 0, 0, new Dictionary<string, int>(), 0, 0, 0, 0,
            0m, 0m, 0m, null, null, null);

    [Theory]
    [InlineData("nifty", "22001")]
    [InlineData("sensex", "Timeout")]
    public void SuccessfulTradesNeverClearTechnicalFindings(string market, string code)
    {
        var key = $"EngineEvidence.{market}.regular";
        DailyTradingDecision Decision(string outcome) => new(market.ToUpperInvariant(),
            "StrategyEvaluation", Now, outcome, 0, null, null, null, "{}", null);
        DailyTradingDecision[] decisions = [Decision("EntryQuoteExpired"), Decision("EntryStage:EntryQuoteExpired"),
            Decision("EntryQualityRejected"), Decision("EntryStage:EntryDeadlineExpired"), Decision("NoSignal")];
        var health = DailyEngineHealthReader.Build(market, [
            new(key, "Faulted", "Entry", code == "Timeout" ? null : code, "System.TimeoutException", 2, Now, Now, null),
            new(key, "EntryDeadlineExpired", "Entry", null, null, 1, Now, Now, null),
            new(key, "DataStale", "Data", null, null, 3, Now, Now, null),
            new(key, "ProtectionDegraded", "PositionManagement", null, null, 1, Now, Now, null),
            new(key, "Scanning", "Entry", null, null, 51, Now, Now, null),
            new("EngineEvidence.other.regular", "Faulted", "Entry", null, null, 33, Now, Now, null)
        ], decisions, null);
        Assert.Equal(8, health.Observations);
        Assert.Contains(health.Issues, issue => issue.Code == code && issue.Count == 2);
        var source = Report(EmptySummary() with { DecisionCount = 5, CompletedTradeCount = 1,
            Wins = 1, NetRealisedPnl = 100m, LastCandleAtUtc = Now }) with
            { Market = market, EngineHealth = [health], Decisions = decisions };
        foreach (var slot in new[] { "NoTradeWatch:1030", "NoTradeWatch:1400", "DailyReport", "TelemetryAudit" })
        {
            var result = OperationalAutomationService.BuildReport(new(slot, new TimeOnly(14, 0)), source, true, null, Now);
            Assert.Equal("Attention", result.Status);
            Assert.True(result.ActionRequired);
            Assert.Equal("100.00", result.Metrics["netPnl"]);
            Assert.Contains(result.Findings, f => f.Contains(code, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void DeadlinesAreDistinguishedFromNormalPriceRejectionsBeforeTheDisplayLimit()
    {
        DailyTradingDecision Decision(string outcome, string reason) => new("BANK-NIFTY",
            "MarketStrategyAudit", Now, outcome, 0, null, null, null, reason, null);
        var decisions = new List<DailyTradingDecision>
        {
            Decision("OpportunityExpired", "The entry deadline passed during input persistence."),
            Decision("OpportunityExpired", "The same entry attempt expired or lost its approved price area.")
                with { CandleTimeUtc = Now.AddMinutes(1) },
            Decision("EntryRevalidationRejected", "Price left the approved area.")
        };
        decisions.AddRange(Enumerable.Repeat(Decision("NoSignal", ""), 501));
        var issue = Assert.Single(DailyEngineHealthReader.Build("bank-nifty", [], decisions, null).Issues);
        Assert.Equal("PersistenceDeadline", issue.Code);
        Assert.Equal(1, issue.Count);
        Assert.Equal(Now, issue.FirstAtUtc);
    }

    [Fact]
    public void ChartHealthCountsBlockedMinutesNotRejectedTradesOrDuplicateSnapshots()
    {
        DailyTradingDecision Miss(string market, string outcome, string reason) =>
            new(market, "Audit", Now, outcome, 0, "LowVolatilityCompression", null, null, reason, null);
        var prior = Miss("NIFTY", "NoSignal", "A complete current session and trading permission are required.");
        var missing = Miss("SENSEX", "DecisionSnapshot:v2", "Sensex price-only context: AwaitingSameMinute;");
        DailyTradingDecision[] decisions = [prior, prior, missing, missing,
            missing with { CandleTimeUtc = Now.AddMinutes(1) }, Miss("NIFTY", "NoSignal", "No breakout")];
        var n = Assert.Single(DailyEngineHealthReader.Build("nifty", [], decisions, null).Issues);
        Assert.Equal("ChartRegimeBlocked", n.Code);
        Assert.Equal(1, n.Count);
        var s = DailyEngineHealthReader.Build("sensex", [
            new("EngineEvidence.sensex.regular", "ChartFuturesRecovered", "ChartScan", null, null,
                1, Now.AddSeconds(61), Now.AddSeconds(61), null)
        ], decisions, null);
        Assert.Equal("Attention", s.Status);
        Assert.Equal(2, s.Observations);
        Assert.Equal("ChartFuturesRecovered", s.Issues[0].Code);
        Assert.Equal("ChartFuturesPending", s.Issues[1].Code);
    }

    [Fact]
    public void IncompleteEvidenceIsNotAHealthyDayAndStrategyRejectionsAreNotFailures()
    {
        var noEvidence = DailyEngineHealthReader.Build("nifty", [], [], null);
        Assert.Equal("Unverified", noEvidence.Status);
        var clean = DailyEngineHealthReader.Build("nifty", [
            new("EngineEvidence.nifty.regular", "EntryTimingRejected", "Entry", null, null, 1, Now, Now, null)
        ], [], null);
        Assert.Equal("No issues recorded", clean.Status);
        var source = Report(EmptySummary() with { DecisionCount = 2, CompletedTradeCount = 1 });
        var slot = new OperationalAutomationService.Slot("DailyReport", new TimeOnly(16, 0));
        Assert.Equal("Healthy", OperationalAutomationService.BuildReport(slot,
            source with { EngineHealth = [clean] }, true, null, Now).Status);
        Assert.Equal("Attention", OperationalAutomationService.BuildReport(slot,
            source with { EngineHealth = [noEvidence] }, true, null, Now).Status);
    }
}
