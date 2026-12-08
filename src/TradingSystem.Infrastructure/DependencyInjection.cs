using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using TradingSystem.Application.Auditing;
using TradingSystem.Application.SystemStatus;
using TradingSystem.Infrastructure.Auditing;
using TradingSystem.Infrastructure.Identity;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.SystemStatus;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Broker.Upstox;
using TradingSystem.Application.MarketData;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Application.Regime;
using TradingSystem.Application.Strategies;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTradingSystemInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("TradingDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:TradingDatabase must be supplied securely.");
        }

        services.AddDbContext<TradingDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.EnableRetryOnFailure(3)));
        services
            .AddOptions<DatabaseInitializationOptions>()
            .Bind(configuration.GetSection(DatabaseInitializationOptions.SectionName));
        services.AddHostedService<DatabaseInitializationService>();
        services
            .AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
            {
                options.Password.RequiredLength = 14;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<TradingDbContext>()
            .AddDefaultTokenProviders();
        services
            .AddOptions<IdentityBootstrapOptions>()
            .Bind(configuration.GetSection(IdentityBootstrapOptions.SectionName));
        services.AddHostedService<IdentityBootstrapService>();

        services
            .AddOptions<TradingModeOptions>()
            .Bind(configuration.GetSection(TradingModeOptions.SectionName))
            .Validate(options => options.Mode is not Domain.TradingMode.Live,
                "Live mode is not available in Phase 1.")
            .ValidateOnStart();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISystemStatusReader, FoundationSystemStatusReader>();
        services.AddScoped<IAuditWriter, EfAuditWriter>();
        services.AddSingleton<PaperBrokerStateStore>();
        services.TryAddSingleton<IPaperBrokerJournal, EfPaperBrokerJournal>();
        services.AddSingleton<PaperBrokerGateway>();
        services.AddSingleton<IBrokerGateway>(provider =>
        {
            var mode = provider.GetRequiredService<IOptions<TradingModeOptions>>().Value.Mode;
            if (mode != Domain.TradingMode.Paper)
            {
                throw new InvalidOperationException(
                    $"No broker gateway is available for {mode} mode in Phase 3.");
            }

            return provider.GetRequiredService<PaperBrokerGateway>();
        });
        services.AddSingleton<IPaperBrokerControl>(provider =>
        {
            _ = provider.GetRequiredService<IBrokerGateway>();
            return provider.GetRequiredService<PaperBrokerGateway>();
        });
        services.AddHostedService<PaperBrokerRecoveryService>();

        services.AddOptions<GrowwOptions>()
            .Bind(configuration.GetSection(GrowwOptions.SectionName))
            .Validate(options => Uri.TryCreate(options.ApiBaseUrl, UriKind.Absolute, out var api) &&
                                 api.Scheme == Uri.UriSchemeHttps,
                "Groww API base URL must be an absolute HTTPS URL.")
            .Validate(options => Uri.TryCreate(options.ExecutionApiBaseUrl, UriKind.Absolute,
                                     out var executionApi) &&
                                 executionApi.Scheme == Uri.UriSchemeHttps,
                "Groww execution API base URL must be an absolute HTTPS URL.")
            .Validate(options => Uri.TryCreate(options.InstrumentMasterUrl, UriKind.Absolute, out var instruments) &&
                                 instruments.Scheme == Uri.UriSchemeHttps,
                "Groww instrument URL must be an absolute HTTPS URL.")
            .Validate(options => options.TimeoutSeconds is >= 1 and <= 60,
                "Groww timeout must be between 1 and 60 seconds.")
            .Validate(options => options.MaximumInstrumentBytes is >= 1_000_000 and <= 128 * 1024 * 1024,
                "Groww instrument size limit is invalid.")
            .ValidateOnStart();
        services.AddSingleton<IGrowwAccessTokenProvider, EnvironmentGrowwAccessTokenProvider>();
        services.AddScoped<IGrowwTokenVault, EfGrowwTokenVault>();
        services.AddScoped<IGrowwTokenRenewalGate, GrowwTokenRenewalGate>();
        services.AddHttpClient(GrowwReadOnlyGateway.ApiClientName, (provider, client) =>
        {
            var groww = provider.GetRequiredService<IOptions<GrowwOptions>>().Value;
            client.BaseAddress = new Uri(groww.ApiBaseUrl, UriKind.Absolute);
            client.Timeout = TimeSpan.FromSeconds(groww.TimeoutSeconds);
        }).AddStandardResilienceHandler();
        // Execution calls intentionally have no automatic retry handler. An ambiguous
        // order-creation outcome is resolved by client reference before any new submit.
        services.AddHttpClient(GrowwBrokerGateway.ApiClientName, (provider, client) =>
        {
            var groww = provider.GetRequiredService<IOptions<GrowwOptions>>().Value;
            client.BaseAddress = new Uri(groww.ExecutionApiBaseUrl, UriKind.Absolute);
            client.Timeout = TimeSpan.FromSeconds(groww.TimeoutSeconds);
            ConfigureExecutionRelay(client, groww);
        });
        services.AddHttpClient(EnvironmentGrowwAccessTokenProvider.AuthClientName,
            (provider, client) =>
            {
                var groww = provider.GetRequiredService<IOptions<GrowwOptions>>().Value;
                client.BaseAddress = new Uri(groww.ExecutionApiBaseUrl, UriKind.Absolute);
                client.Timeout = TimeSpan.FromSeconds(groww.TimeoutSeconds);
                ConfigureExecutionRelay(client, groww);
            });
        services.AddSingleton<GrowwBrokerGateway>();
        services.AddSingleton<ILiveExecutionBrokerGateway>(p => p.GetRequiredService<GrowwBrokerGateway>());
        services.AddOptions<UpstoxExecutionOptions>().Bind(configuration.GetSection(UpstoxExecutionOptions.SectionName))
            .Validate(x => !x.Enabled || (Uri.TryCreate(x.ApiBaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.Host == "relay.174-138-120-226.nip.io" && uri.AbsolutePath == "/upstox/" &&
                x.RedirectUri == "https://sarthico.com/api/upstox-execution/callback" &&
                !string.IsNullOrWhiteSpace(x.AccountId)), "Upstox execution requires a pinned account and approved HTTPS relay/callback.")
            .ValidateOnStart();
        services.AddScoped<UpstoxExecutionAuthorization>();
        services.AddScoped<IUpstoxExecutionCredentialProvider>(p => p.GetRequiredService<UpstoxExecutionAuthorization>());
        services.AddScoped<IUpstoxExecutionAuthorization>(p => p.GetRequiredService<UpstoxExecutionAuthorization>());
        services.AddSingleton<UpstoxExecutionHttp>();
        services.AddSingleton<UpstoxBrokerGateway>();
        services.AddHttpClient(UpstoxExecutionAuthorization.AuthClient, c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient(UpstoxExecutionHttp.ClientName, (p, c) =>
        {
            c.BaseAddress = new Uri(p.GetRequiredService<IOptions<UpstoxExecutionOptions>>().Value.ApiBaseUrl);
            c.Timeout = TimeSpan.FromSeconds(15);
            var key = Environment.GetEnvironmentVariable("GROWW_EXECUTION_RELAY_KEY");
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Execution relay credential is missing.");
            c.DefaultRequestHeaders.Add("X-Sarthi-Relay-Key", key);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddOptions<LiveExecutionOptions>()
            .Bind(configuration.GetSection(LiveExecutionOptions.SectionName))
            .Validate(value => value.PaperParityMode == "PaperFillAndLifecycle",
                "Live execution must mirror paper quantity and lifecycle rather than use an independent trading policy.")
            .Validate(value => value.PollIntervalSeconds is >= 1 and <= 30 &&
                               value.SignalMaximumAgeSeconds is >= 30 and <= 300,
                "Live execution polling and signal freshness settings are invalid.")
            .Validate(value => value.AllowedMarkets.Length > 0 && value.AllowedMarkets.All(market =>
                    market is "NIFTY" or "SENSEX" or "BANK-NIFTY"),
                "Only supported index markets may be enabled for controlled live testing.")
            .ValidateOnStart();
        services.AddScoped<ILiveTradingArmService, EfLiveTradingArmService>();
        services.AddSingleton<LiveExecutionWakeSignal>();
        services.AddSingleton<LiveEntryReadiness>();
        services.AddHostedService<AutomaticLiveExecutionService>();
        services.AddHostedService<UpstoxAutomaticLiveExecutionService>();
        services.AddHostedService<GrowwLiveAccountNotifications>();
        services.AddHostedService<LiveRoutingBaselineService>();
        services.AddHttpClient(GrowwReadOnlyGateway.InstrumentClientName, (provider, client) =>
        {
            var groww = provider.GetRequiredService<IOptions<GrowwOptions>>().Value;
            client.Timeout = TimeSpan.FromSeconds(groww.TimeoutSeconds);
        }).AddStandardResilienceHandler();
        services.AddSingleton<IGrowwReadOnlyGateway, GrowwReadOnlyGateway>();
        services.AddSingleton<PaperDataSource>();
        services.AddSingleton<UpstoxPaperQuoteCache>();
        services.AddSingleton<ProtectionQuoteCache>();
        services.AddSingleton<WorkspaceOptionStreamCache>();
        services.AddScoped<IWorkspaceValuationReader, WorkspaceValuationReader>();
        services.AddSingleton<WorkspaceValuationSnapshots>();
        services.AddSingleton<IWorkspaceValuationSnapshots>(p => p.GetRequiredService<WorkspaceValuationSnapshots>());
        services.AddSingleton<WorkspaceIndexQuoteCache>();
        services.AddSingleton<IWorkspaceIndexQuoteSink>(p => p.GetRequiredService<WorkspaceIndexQuoteCache>());
        services.AddHostedService<WorkspaceIndexQuoteWorker>();
        services.AddHttpClient(UpstoxIndexStreamTransport.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 8192;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(static _ => true);
        services.AddSingleton<IUpstoxIndexSocketFactory, UpstoxIndexSocketFactory>();
        services.AddSingleton<IUpstoxIndexStreamTransport, UpstoxIndexStreamTransport>();
        services.AddSingleton<IWorkspaceIndexStreamOwner, WorkspaceIndexStreamOwner>();
        services.AddHostedService<UpstoxIndexStreamingService>();
        services.AddHostedService<WorkspaceValuationWorker>();
        services.AddSingleton<PositionLifecycleGate>();
        services.AddSingleton<UpstoxPaperDataClient>();
        services.AddHostedService<WorkspaceOptionCatalogWarmup>();
        services.AddSingleton<TradingSystem.Application.Research.Swing.ISwingScanDataSource>(p => p.GetRequiredService<UpstoxPaperDataClient>());
        services.AddSingleton<TradingSystem.Application.Research.Swing.SwingScannerBoardService>();
        services.AddSingleton<SwingAutomationService>();
        services.AddSingleton<ISwingAutomationReader>(p => p.GetRequiredService<SwingAutomationService>());
        services.AddHostedService(p => p.GetRequiredService<SwingAutomationService>());
        services.AddSingleton<PaperMarketDataGateway>();
        services.AddHostedService<PaperDataContinuityService>();
        services.AddSingleton<ReplayBlobStorage>();
        services.AddSingleton<IReplayArchiveCache>(provider => provider.GetRequiredService<ReplayBlobStorage>());
        services.AddHostedService(provider => provider.GetRequiredService<ReplayBlobStorage>());
        services.AddSingleton<HistoricalQuoteArchive>();
        services.AddSingleton<IHistoricalQuoteArchive>(provider => provider.GetRequiredService<HistoricalQuoteArchive>());
        services.AddHostedService(provider => provider.GetRequiredService<HistoricalQuoteArchive>());
        services.AddHttpClient(GrowwHistoricalFeedTransport.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.groww.in/");
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(static _ => true);
        services.AddOptions<HistoricalFeedCaptureOptions>()
            .Bind(configuration.GetSection(HistoricalFeedCaptureOptions.SectionName))
            .Validate(value => value.MaximumInstruments is >= 1 and <= 500 && value.SampleSeconds is >= 1 and <= 2,
                "Historical feed must fit 1000 price/depth subjects (at most 500 instruments) and use a 1–2 second sample cadence.")
            .ValidateOnStart();
        services.AddSingleton<IGrowwHistoricalFeedTransport, GrowwHistoricalFeedTransport>();
        if (ReplayRecorderHosting.IsRecorder(configuration) || UpstoxIndependentCaptureService.Enabled(configuration) ||
            !string.IsNullOrWhiteSpace(configuration["ReplayBackup:UpstoxAnalyticsToken"]))
        {
            foreach (var name in new[] { UpstoxReplayBackupCapture.ClientName, UpstoxReplayBackupCapture.CatalogClientName })
            services.AddHttpClient(name, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(name == UpstoxReplayBackupCapture.CatalogClientName ? 45 : 12);
                client.MaxResponseContentBufferSize = (name == UpstoxReplayBackupCapture.CatalogClientName ? 8 : 4) * 1024 * 1024;
                // Upstox's public catalog CDN rejects requests without a User-Agent.
                // Identify our client honestly; never attach the quote credential here.
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sarthico-Replay/1.0");
            })
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RedactLoggedHeaders(static _ => true);
            services.AddSingleton<UpstoxReplayBackupCapture>();
            services.AddSingleton<UpstoxHistoricalCandleBackup>();
        }
        services.AddSingleton<ResearchCapturePulse>();
        services.AddSingleton<GrowwHistoricalFeedCaptureService>();
        services.AddHostedService(provider => provider.GetRequiredService<GrowwHistoricalFeedCaptureService>());
        if (UpstoxIndependentCaptureService.Enabled(configuration)) services.AddHostedService<UpstoxIndependentCaptureService>();
        services.AddHostedService<GrowwReplayReceiptFallback>();
        services.AddHostedService<HistoricalAfterMarketBackfillService>();
        services.AddScoped<GrowwInstrumentSynchronizer>();
        services.AddScoped<IGrowwInstrumentSynchronizer>(provider =>
            provider.GetRequiredService<GrowwInstrumentSynchronizer>());
        services.AddScoped<IHistoricalInstrumentMasterCapturer>(provider =>
            provider.GetRequiredService<GrowwInstrumentSynchronizer>());
        services.AddHostedService<GrowwInstrumentSynchronizationService>();
        services.AddSingleton<MarketDataHealthMonitor>();
        services.AddSingleton<IMarketDataHealthReader>(provider => provider.GetRequiredService<MarketDataHealthMonitor>());
        services.AddSingleton<FuturesFeedHealthMonitor>();
        services.AddSingleton<IFuturesFeedHealthReader>(provider =>
            provider.GetRequiredService<FuturesFeedHealthMonitor>());
        services.AddScoped<IMarketDataPersistence, EfMarketDataPersistence>();
        services.AddOptions<MarketDataOptions>()
            .Bind(configuration.GetSection(MarketDataOptions.SectionName))
            .Validate(options => options.MaximumAgeSeconds is >= 1 and <= 300,
                "Market-data maximum age must be between 1 and 300 seconds.")
            .Validate(options => options.CandleIntervalSeconds is >= 1 and <= 86400,
                "Candle interval must be between 1 second and 1 day.")
            .ValidateOnStart();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<MarketDataOptions>>().Value;
            return new MarketDataValidator(provider.GetRequiredService<TimeProvider>(),
                TimeSpan.FromSeconds(options.MaximumAgeSeconds));
        });
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<MarketDataOptions>>().Value;
            return new CandleAggregator(options.CandleIntervalSeconds);
        });
        services.AddScoped<MarketDataProcessor>();
        services.AddOptions<LiveNiftyOptions>()
            .Bind(configuration.GetSection(LiveNiftyOptions.SectionName))
            .Validate(options => options.PollIntervalSeconds is >= 1 and <= 30,
                "Live Nifty poll interval must be between 1 and 30 seconds.")
            .Validate(options => options.WorkspaceCandleCount is >= 30 and <= 1500,
                "Live Nifty workspace candle count must be between 30 and 1000.")
            .Validate(options => options.Exchange == "NSE" && options.Segment == "CASH" &&
                                 options.TradingSymbol == "NIFTY",
                "The initial live market workspace is restricted to the NSE NIFTY cash index.")
            .ValidateOnStart();
        services.AddSingleton<GrowwQuoteNormalizer>();
        services.AddSingleton<LiveNiftyFeedState>();
        services.AddSingleton<WorkspaceChartCache>();
        services.AddHttpClient(WorkspaceHolidayCalendar.ClientName, client => client.Timeout = TimeSpan.FromSeconds(3));
        services.AddSingleton<WorkspaceHolidayCalendar>();
        services.AddHostedService<UpstoxChartDisplay>();
        services.AddSingleton<MultiMarketFeedState>();
        services.AddSingleton<MarketWorkspaceRefreshQueue>();
        services.AddHostedService<MarketWorkspaceRefreshService>();
        services.AddSingleton<HeroZeroMonitorState>();
        services.AddSingleton<IHeroZeroMonitorReader>(provider => provider.GetRequiredService<HeroZeroMonitorState>());
        services.AddScoped<ITradingWorkspaceReader, EfTradingWorkspaceReader>();
        services.AddScoped<IPaperTradingReportReader, EfPaperTradingReportReader>();
        services.AddScoped<IHistoricalReplayReportReader, EfHistoricalReplayReportReader>();
        services.AddScoped<IHistoricalReplayArchiveReader, EfHistoricalReplayArchiveReader>();
        services.AddScoped<HistoricalNormalReplayComparisonService>();
        services.AddScoped<HistoricalGapAwareReplayService>();
        services.AddScoped<SessionPolicySettings>();
        services.AddScoped<IRecordedPaperSessionReader, EfRecordedPaperSessionReader>();
        services.AddSingleton<IHistoricalPolicyBuildStore, FileHistoricalPolicyBuildStore>();
        services.AddHostedService<HistoricalPolicyBuildCaptureService>();
        services.AddSingleton<IHistoricalNormalReplayRunStore, FileHistoricalNormalReplayRunStore>();
        services.AddSingleton<IHistoricalReplayInputCheckpointStore, FileHistoricalReplayInputCheckpointStore>();
        services.AddSingleton<FileHistoricalFeedManifestReader>();
        services.AddScoped<ISelfImprovementResearchReader, EfSelfImprovementResearchReader>();
        services.AddScoped<IDailyResearchPipelineV2Reader, EfDailyResearchPipelineV2Reader>();
        services.AddScoped<IDailyTradingDiagnosticsReader, EfDailyTradingDiagnosticsReader>();
        services.AddScoped<ILiveProtectionMonitor, EfLiveProtectionMonitor>();
        services.AddScoped<IEngineEvidenceReader, EfEngineEvidenceReader>();
        services.AddScoped<ILiveTradeDiagnosticsReader, EfLiveTradeDiagnosticsReader>();
        services.AddScoped<IOperationalAutomationReportReader, EfOperationalAutomationReportReader>();
        services.AddOptions<OperationalAutomationOptions>()
            .Bind(configuration.GetSection(OperationalAutomationOptions.SectionName));
        services.AddHostedService<OperationalAutomationService>();
        services.TryAddSingleton<ILiveMarketDataPublisher, NullLiveMarketDataPublisher>();
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<GrowwNiftyLiveMarketDataService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<GrowwAdditionalMarketDataService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddOptions<OptionResearchCaptureOptions>()
            .Bind(configuration.GetSection(OptionResearchCaptureOptions.SectionName))
            .Validate(value => value.IntervalSeconds is >= 60 and <= 900 &&
                               value.StrikesEachSide is >= 2 and <= 30 &&
                               TimeOnly.TryParseExact(value.SessionStart, "HH:mm", out _) &&
                               TimeOnly.TryParseExact(value.SessionEnd, "HH:mm", out _),
                "Option research capture settings are invalid.")
            .ValidateOnStart();
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<GrowwOptionResearchCaptureService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddScoped<GrowwHistoricalCandleImporter>();
        services.AddScoped<GrowwHistoricalResearchImporter>();
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<GrowwNiftyFuturesMarketDataService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<GrowwSensexFuturesMarketDataService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddOptions<HeroZeroOptions>()
            .Bind(configuration.GetSection(HeroZeroOptions.SectionName))
            .Validate(value => value.ScanIntervalSeconds is >= 15 and <= 300 &&
                               value.ManagementIntervalSeconds is >= 2 and <= 15 &&
                               value.TargetPremium > 0 && value.MinimumPremium > 0 &&
                               value.MaximumPremium > value.MinimumPremium &&
                               value.MaximumSpreadPercent is > 0 and <= 30 &&
                               value.MaximumPremiumImbalancePercent is >= 0 and <= 100 &&
                               value.MinimumCandidateScore is >= 0.5m and <= 1m &&
                               value.MaximumCombinedPremium > 0 &&
                               value.CombinedStopLossPercent is > 0 and <= 50 &&
                               value.CombinedProfitActivationPercent is > 0m and <= 100m &&
                               value.WinnerActivationMultiple is >= 1.25m and <= 5m &&
                               value.WinnerTrailingFraction is > 0 and < 0.5m &&
                               value.NiftyMaximumStrikeDistance is >= 50m and <= 200m &&
                               value.SensexMaximumStrikeDistance is >= 100m and <= 500m &&
                               TimeOnly.TryParseExact(value.EntryWindowStart, "HH:mm", out var start) &&
                               TimeOnly.TryParseExact(value.EntryCutoff, "HH:mm", out var cutoff) &&
                               TimeOnly.TryParseExact(value.ForcedExit, "HH:mm", out var forcedExit) &&
                               start < cutoff && cutoff < forcedExit,
                "Hero Zero paper strategy settings are invalid.")
            .ValidateOnStart();
        services.AddSingleton<TradingEngineEvidenceRecorder>();
        services.AddSingleton<IReplayMarketDataRecorder>(provider => provider.GetRequiredService<TradingEngineEvidenceRecorder>());
        services.AddScoped<IReplayObservedInputStore, EfReplayObservedInputStore>();
        services.AddHostedService(provider => provider.GetRequiredService<TradingEngineEvidenceRecorder>());
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<HeroZeroPaperTradingService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddOptions<IntradayExpansionPairOptions>()
            .Bind(configuration.GetSection(IntradayExpansionPairOptions.SectionName))
            .Validate(value => value.ScanIntervalSeconds is >= 15 and <= 300 &&
                               value.TargetPremium > 0m && value.MinimumPremium > 0m &&
                               value.MaximumPremium > value.MinimumPremium &&
                               value.MaximumCombinedPremium > value.MaximumPremium &&
                               value.MaximumPremiumImbalance is >= 1m and <= 2m &&
                               value.MaximumSpreadPercent is > 0m and <= 15m &&
                               value.BasketStopPercent is >= .25m and <= .30m &&
                               value.MaximumBasketRisk > 0m &&
                               value.MinimumExpansionPercent is > 0m and <= .25m &&
                               value.RunnerTrailFraction is > 0m and < .5m &&
                               value.MaximumLots is >= 1 and <= 5 &&
                               value.MaximumPairsPerDay is >= 1 and <= 3 &&
                               value.CooldownMinutes is >= 30 and <= 180,
                "Intraday expansion-pair settings are invalid.")
            .ValidateOnStart();
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<IntradayExpansionPairService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddOptions<MarketRegimeOptions>()
            .Bind(configuration.GetSection(MarketRegimeOptions.SectionName))
            .Validate(options => options.MinimumDataQuality is >= 0 and <= 1 &&
                                 options.MinimumTradingConfidence is >= 0 and <= 1,
                "Market-regime quality and confidence thresholds must be between 0 and 1.")
            .ValidateOnStart();
        services.AddSingleton(provider => new MarketRegimeEngine(
            provider.GetRequiredService<IOptions<MarketRegimeOptions>>().Value));
        services.AddSingleton<MarketRegimeMonitor>();
        services.AddSingleton<IMarketRegimeReader>(provider => provider.GetRequiredService<MarketRegimeMonitor>());
        services.AddScoped<IMarketRegimePersistence, EfMarketRegimePersistence>();
        services.AddScoped<MarketRegimeService>();
        services.AddOptions<OpeningRangeBreakoutOptions>()
            .Bind(configuration.GetSection("Strategies:OpeningRangeBreakout"))
            .Validate(options => options.RewardToRiskRatio >= 1m &&
                                 options.MaximumTradesPerDay is >= 1 and <= 3,
                "Opening-range strategy settings are invalid.")
            .ValidateOnStart();
        services.AddOptions<PriceActionStrategyOptions>()
            .Bind(configuration.GetSection("Strategies:PriceAction"))
            .Validate(options => options.MinimumScore is >= 0.50m and <= 1m &&
                                 options.RewardToRiskRatio >= 1m &&
                                 options.MaximumTradesPerStrategyPerDay is >= 1 and <= 3 &&
                                 options.MaximumTradesPerDay is >= 1 and <= 3,
                "Price-action strategy settings are invalid.")
            .ValidateOnStart();
        services.AddSingleton<ITradingStrategy>(provider =>
        {
            var priceAction = provider.GetRequiredService<IOptions<PriceActionStrategyOptions>>().Value;
            return IndexStrategyPortfolio.Create(priceAction,
                provider.GetRequiredService<IOptions<OpeningRangeBreakoutOptions>>().Value);
        });
        services.AddOptions<PreliminaryRiskOptions>()
            .Bind(configuration.GetSection("Risk:Preliminary"))
            .Validate(options => options.MaximumRiskPerTrade > 0 && options.MaximumQuantity > 0 &&
                                 options.MaximumTradesPerDay is >= 1 and <= 3,
                "Preliminary risk settings are invalid.")
            .ValidateOnStart();
        services.AddSingleton(provider => new PreliminaryRiskEngine(
            provider.GetRequiredService<IOptions<PreliminaryRiskOptions>>().Value));
        services.AddScoped<PaperTradeLifecycleService>();
        services.AddScoped<IPaperLifecycleAuditStore, EfPaperLifecycleAuditStore>();
        services.AddScoped<IPaperKillSwitchService, EfPaperKillSwitchService>();
        services.AddScoped<IPaperDailyLossOverrideService, EfPaperDailyLossOverrideService>();
        services.AddScoped<ITradingLotConfigurationService, EfTradingLotConfigurationService>();
        services.AddOptions<PaperTradeResetOptions>()
            .Bind(configuration.GetSection(PaperTradeResetOptions.SectionName));
        services.AddHostedService<PaperTradeResetService>();
        services.AddOptions<AutomatedPaperTradingOptions>()
            .Bind(configuration.GetSection(AutomatedPaperTradingOptions.SectionName))
            .Validate(options => options.EvaluationIntervalSeconds is >= 2 and <= 60 &&
                                 options.NoTradeAuditIntervalMinutes is >= 5 and <= 60 &&
                                 options.MaximumDailyLoss > 0 &&
                                 options.MaximumEntrySlippagePercent is > 0 and <= 1 &&
                                 options.MaximumOptionSpreadPercent is > 0 and <= 10 &&
                                 options.MaximumOptionPremium > 0 &&
                                 options.MinimumOptionVolume >= 0 && options.MinimumOptionOpenInterest >= 0 &&
                                 options.OptionStopLossPercent is > 0 and <= 50 &&
                                   options.OptionRewardToRiskRatio is >= 1 and <= 5 &&
                                   options.MaximumOptionLots is >= 1 and <= 10 &&
                                   options.MaximumOptionDaysToExpiry is >= 1 and <= 31 &&
                                   options.ExpiryDayInTheMoneySteps is >= 0 and <= 3 &&
                                   options.NormalInTheMoneySteps is >= 0 and <= 3 &&
                                   options.OptionStrikeStep > 0 &&
                                   options.BreakEvenTriggerRiskMultiple is > 0 and <= 5 &&
                                   options.TrailingStopRiskMultiple is > 0 and <= 5 &&
                                   options.TargetExtensionMinimumConfidence is >= 0.5m and <= 1m &&
                                   options.ProfitLockTriggerRiskMultiple is > 0 and <= 5 &&
                                   options.ProfitLockRiskMultiple >= 0 &&
                                   options.ProfitLockRiskMultiple < options.ProfitLockTriggerRiskMultiple &&
                                   options.PartialProfitRiskMultiple is > 0 and <= 5 &&
                                   options.PartialExitFraction is > 0 and < 1 &&
                                   options.MinimumReversalStructureStrength is >= 0.5m and <= 1m &&
                                   options.RequiredReversalEvidenceCount is >= 2 and <= 4 &&
                                   options.ReversalProfitLockFraction is > 0 and < 1 &&
                                   options.ExitResearchMaximumDelayMinutes is >= 1 and <= 10 &&
                                   options.MinimumSignalCandles is >= 4 and <= 21 &&
                                   options.MinimumFuturesConfirmationCandles is >= 2 and <= 21 &&
                                   options.MaximumResearchEntriesPerDay is >= 1 and <= 20 &&
                                   options.MaximumDirectionalRecoveryEntriesPerDay is >= 0 and <= 5 &&
                                   options.MaximumConsecutiveLosses is >= 1 and <= 10 &&
                                   options.LossCooldownMinutes is >= 5 and <= 120 &&
                                   options.MaximumResearchEntriesPerDay is >= 1 and <= 20 &&
                                   options.MaximumConsecutiveLosses is >= 1 and <= 10 &&
                                   options.LossCooldownMinutes is >= 5 and <= 120 &&
                                 TimeOnly.TryParseExact(options.EntryWindowStart, "HH:mm", out _) &&
                                 TimeOnly.TryParseExact(options.OpeningRangeEnd, "HH:mm", out _) &&
                                 TimeOnly.TryParseExact(options.EntryCutoff, "HH:mm", out _) &&
                                 TimeOnly.TryParseExact(options.ForcedExit, "HH:mm", out _),
                "Automated paper-trading settings are invalid.")
            .ValidateOnStart();
        services.AddSingleton<PaperAutomationState>();
        services.AddSingleton<IPaperAutomationReader>(provider =>
            provider.GetRequiredService<PaperAutomationState>());
        services.AddSingleton<AutomatedPaperTradingService>();
        services.AddHostedService(provider => provider.GetRequiredService<AutomatedPaperTradingService>());
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<MultiMarketPaperTradingService>(provider, provider.GetRequiredService<PaperMarketDataGateway>()));
        services.AddHostedService(provider => provider.GetRequiredService<MultiMarketPaperTradingService>());
        services.AddHostedService<PositionProtectionWorker>();
        services.AddHostedService<SelfImprovementResearchService>();
        services.AddHostedService<DailyResearchPipelineV2Service>();

        return services;
    }

    private static void ConfigureExecutionRelay(HttpClient client, GrowwOptions groww)
    {
        var directApi = new Uri(groww.ApiBaseUrl, UriKind.Absolute);
        if (client.BaseAddress == directApi)
            return;

        var relayKey = Environment.GetEnvironmentVariable(
            groww.ExecutionRelayKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(relayKey))
            throw new InvalidOperationException(
                $"{groww.ExecutionRelayKeyEnvironmentVariable} is required when Groww execution uses a relay.");
        client.DefaultRequestHeaders.Add("X-Sarthi-Relay-Key", relayKey);
    }
}
