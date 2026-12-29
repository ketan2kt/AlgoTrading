import { AsyncPipe, DatePipe, DecimalPipe, NgTemplateOutlet, PercentPipe } from '@angular/common';
import { ChangeDetectorRef, Component, HostListener, inject, OnDestroy, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterOutlet } from '@angular/router';
import { catchError, finalize, of, startWith, Subscription } from 'rxjs';
import { AuthService, CurrentUser } from './auth.service';
import { NiftyChartComponent } from './nifty-chart.component';
import { MarketReads } from './market-read';
import { savedChartIndicators } from './chart-indicator-preferences';
import { TradeExitPriceComponent } from './trade-exit-price.component';
import { CompactTradeLedgerComponent } from './compact-trade-ledger.component';
import {DailyConfidenceComponent,EntryConfidenceComponent,confidenceText} from './entry-confidence';
import { PublicHomeComponent } from './public-home.component';
import { AdminPanelComponent } from './admin-panel.component';
import { GrowwTokenService, GrowwTokenStatus } from './groww-token.service';
import { SystemStatusService } from './system-status.service';
import { mergeChartEntries, mergeWorkspaceSnapshot, OperationalAutomationReport, TradingWorkspaceSnapshot, WorkspaceTradeOverlay } from './trading-workspace';
import {applyWorkspaceValuation, quoteFresh, quoteLabel, valuationPollDue, WorkspaceIndexQuote, WorkspaceValuationSnapshot} from './workspace-valuation';
import { compactContractName } from './contract-name';
import { indexChange } from './index-change';
import { activeTradeCount, CompletedDeskPortfolio, deskMarkets, isDeskMarket } from './desk-portfolio';
import { marketCodeForSnapshot, tradeAlertTransition, TradeAlertKind, TradingMarketCode } from './trade-alerts';
import { TradingWorkspaceService } from './trading-workspace.service';
import { PaperRiskService } from './paper-risk.service';
import { GrowwLivePosition, GrowwPositionsService } from './groww-positions.service';
import { DailyDiagnostics, PaperPnlSummary, PaperReportService, PaperTradingReport, PaperTradeHistoryItem } from './paper-report.service';
import { HeroZeroMonitor, HeroZeroService } from './hero-zero.service';
import { SwingScannerComponent } from './swing-scanner.component';
import { SessionTimelineComponent } from './session-timeline.component';
import { ShadowExecutionComponent } from './shadow-execution.component';
import { DailyProfitReviewComponent } from './daily-profit-review.component';
import { DailyCapitalSummaryComponent } from './daily-capital-summary.component';
import { DailyStrategyReviewComponent } from './daily-strategy-review.component';
import { LiveProtectionMonitorComponent } from './live-protection-monitor.component';
import { MarketControlsComponent } from './market-controls.component';
import {
  buildMarketNarratorEvents,
  MarketNarratorEvent,
  NarratorCategory,
  narratorCategories,
  NarratorMode,
  selectHighSignalNarratorEvents,
} from './market-narrator';

@Component({
  selector: 'app-root',
  imports: [AsyncPipe, DatePipe, DecimalPipe, NgTemplateOutlet, PercentPipe, FormsModule, NiftyChartComponent, TradeExitPriceComponent, CompactTradeLedgerComponent, EntryConfidenceComponent, DailyConfidenceComponent, PublicHomeComponent, AdminPanelComponent, RouterOutlet, MarketControlsComponent, SwingScannerComponent, SessionTimelineComponent, ShadowExecutionComponent, DailyProfitReviewComponent, DailyCapitalSummaryComponent, DailyStrategyReviewComponent, LiveProtectionMonitorComponent],
  templateUrl: './app.html',
  styleUrls: ['./app.scss', './trading-desk.scss', './chart-terminal.scss'],
})
export class App implements OnInit, OnDestroy {
  private readonly valuations=new Map<string,WorkspaceValuationSnapshot>();
  private readonly valuationRequests=new Set<string>();
  private readonly valuationAttempts=new Map<string,number>();
  private readonly indexQuotes=new Map<string,WorkspaceIndexQuote>();
  protected marketReads=new MarketReads();
  protected chartOptions=savedChartIndicators(true);
  protected chartPanelOpen=true;
  protected readonly quoteFresh=quoteFresh;
  protected readonly quoteLabel=quoteLabel;
  protected tradeNet(t:WorkspaceTradeOverlay):number|null {
    return t.exitTimeUtc ? t.realisedPnl : quoteFresh(t,this.marketClockNow) ? t.openPnlEstimate?.net ?? null : null;
  }
  protected openViewNet(view:TradingWorkspaceSnapshot):number|null {
    const open=view.overlays.filter(t=>t.entryTimeUtc&&!t.exitTimeUtc);
    return open.some(t=>this.tradeNet(t)==null) ? null : open.reduce((sum,t)=>sum+this.tradeNet(t)!,0);
  }
  protected displaySessionNet(view:TradingWorkspaceSnapshot):number|null {
    const open=this.openViewNet(view);
    return open==null || !view.completedTradePnl ? null : view.completedTradePnl.netPnl+open;
  }
  protected readonly indexChange = (view:TradingWorkspaceSnapshot)=>indexChange(view,this.marketClockNow);
  protected readonly deskMarketTabs = deskMarkets.map(code => ({code, label: code === 'nifty' ? 'Nifty' : 'Sensex'}));
  private readonly completedPortfolio = new CompletedDeskPortfolio();
  protected portfolioSummary() { return this.completedPortfolio.read(); }
  protected marketClosedPnl(market:TradingMarketCode) { return this.completedPortfolio.readMarket(market); }
  protected marketTabQuote(market:TradingMarketCode) {
    const view=this.marketViews.get(market);
    return view ? indexChange(view,this.marketClockNow) : null;
  }
  protected terminalMenuOpen = false;
  protected chartToolsOpen = false;
  protected tradeHistoryOpen = false;
  @HostListener('document:keydown.escape')
  protected closeTerminalPanels():void {
    this.terminalMenuOpen=false;this.chartToolsOpen=false;this.tradeHistoryOpen=false;
  }
  protected marketOpenPositions(market:TradingMarketCode) {
    const view=this.marketViews.get(market);
    return view ? this.openDeskTrades(view) : [];
  }
  protected marketSnapshotLabel(market:TradingMarketCode):string {
    const view=this.marketViews.get(market);
    if (!view) return 'Loading positions';
    const pulse=this.valuations.get(market);
    if(pulse && this.marketClockNow-Date.parse(pulse.observedAtUtc)<4000){
      return pulse.positions.some(p=>!p.closedAtUtc) ? 'Syncing positions' : 'No open positions';
    }
    return this.recentView(view) ? 'No open positions' : 'Last snapshot · no open positions';
  }
  protected marketSnapshotStale(market:TradingMarketCode):boolean {
    const view=this.marketViews.get(market);
    const pulse=this.valuations.get(market);
    return !view || (!this.recentView(view) && (!pulse || this.marketClockNow-Date.parse(pulse.observedAtUtc)>=4000));
  }
  protected openTerminalTrade(market:TradingMarketCode, signalId:string):void {
    this.openMarket(market);
    this.showDeskTrade(signalId);
  }
  protected activeMarketTrades(market:TradingMarketCode) { return activeTradeCount(this.marketViews.get(market)); }
  protected marketPositionHint(market:TradingMarketCode):string {
    const view=this.marketViews.get(market);
    return view ? `${activeTradeCount(view)} active trades · snapshot ${new Date(view.observedAtUtc).toLocaleTimeString('en-IN',{timeZone:'Asia/Kolkata'})} IST` : 'Waiting for market snapshot';
  }
  private readonly statusService = inject(SystemStatusService);
  private readonly auth = inject(AuthService);
  private readonly workspaceService = inject(TradingWorkspaceService);
  private readonly growwTokenService = inject(GrowwTokenService);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly paperRisk = inject(PaperRiskService);
  private readonly growwPositionsService = inject(GrowwPositionsService);
  private readonly paperReportService = inject(PaperReportService);
  private readonly heroZeroService = inject(HeroZeroService);
  private readonly subscriptions = new Subscription();

  protected user: CurrentUser | null = null;
  protected checkingSession = true;
  protected loginBusy = false;
  protected loginError = '';
  protected username = '';
  protected password = '';
  protected workspace: TradingWorkspaceSnapshot | null = null;
  private readonly marketViews = new Map<TradingMarketCode, TradingWorkspaceSnapshot>();
  protected readonly strategyDesk={views:this.marketViews,pulses:this.valuations};
  private readonly pendingViews = new Set<TradingMarketCode>();
  private primedMarkets = false;
  protected cachedPreview = false;
  protected workspaceError = '';
  protected tradeExitError = '';
  protected readonly requestedTradeExits = new Set<string>();
  protected tokenStatus: GrowwTokenStatus = {
    isConfigured: false,
    isExpired: false,
    expiresAtUtc: null,
    updatedAtUtc: null,
    source: 'Loading',
  };
  protected tokenStatusLoading = true;
  protected growwAccessToken = '';
  protected tokenBusy = false;
  protected tokenError = '';
  protected tokenSuccess = '';
  protected instrumentSyncBusy = false;
  protected showTokenForm = false;
  protected killSwitchActive: boolean | null = null;
  private killSwitchRevision = 0;
  protected killSwitchBusy = false;
  protected killSwitchMessage = '';
  protected dailyLossOverrideActive = false;
  protected dailyLossOverrideBusy = false;
  protected dailyLossOverrideMessage = '';
  protected logsOpen = false;
  protected growwPositionsOpen = false;
  protected growwPositionsLoading = false;
  protected growwPositionsError = '';
  protected growwPositions: GrowwLivePosition[] = [];
  protected growwPositionsObservedAt = '';
  protected reportOpen = false;
  protected reportLoading = false;
  protected reportError = '';
  protected report: PaperTradingReport | null = null;
  protected swingScannerOpen = false;
  protected dailyAnalysisOpen = false;
  protected dailyAnalysisLoading = false;
  protected dailyAnalysisError = '';
  protected dailyAnalysis: DailyDiagnostics | null = null;
  protected dailyAnalysisDate = this.isoDateDaysAgo(0);
  protected dailyAnalysisDates: string[] = [];
  protected dailyAnalysisFirstDate = this.isoDateDaysAgo(366);
  protected dailyAnalysisLastDate = this.isoDateDaysAgo(0);
  protected dailyAnalysisSessionsError = '';
  private dailyAnalysisRequest?: Subscription;
  private dailyAnalysisSessionsRequest?: Subscription;
  private dailyAnalysisHasSelection = false;
  protected dailyAnalysisPromptCopied = false;
  protected dailyAnalysisTradesCopied = false;
  protected dailyAnalysisTradesCopyError = false;
  protected pnlReportOpen = false;
  protected pnlReportLoading = false;
  protected pnlReportError = '';
  protected pnlSummary: PaperPnlSummary | null = null;
  protected pnlFrom = this.isoDateDaysAgo(30);
  protected pnlTo = this.isoDateDaysAgo(0);
  protected pnlMarket = 'all';
  protected tradeFilter = '';
  protected heroZeroOpen = false;
  protected heroZeroLoading = false;
  protected heroZeroError = '';
  protected heroZero: HeroZeroMonitor | null = null;
  private heroZeroPollTimer: ReturnType<typeof setInterval> | null = null;
  private marketClockTimer: ReturnType<typeof setInterval> | null = null;
  protected marketClockNow = Date.now();
  protected controlsOpen = false;
  protected reportsOpen = false;
  private tradeStates = new Map<string, string>();
  private initializedTradeMarkets = new Set<TradingMarketCode>();
  protected marketTabAlerts = new Map<TradingMarketCode, TradeAlertKind>();
  private marketTabAlertTimers = new Map<TradingMarketCode, ReturnType<typeof setTimeout>>();
  private readonly armTradeAlerts = (): void => this.ensureTradeAlertsReady();
  protected narratorOpen = false;
  protected narratorMode: NarratorMode = this.readNarratorMode();
  protected narratorVoiceEnabled = this.readNarratorVoiceEnabled();
  protected readonly narratorCategories = narratorCategories;
  protected enabledNarratorCategories = this.readNarratorCategories();
  protected narratorTranscript: MarketNarratorEvent[] = [];
  protected narratorToasts: MarketNarratorEvent[] = [];
  private narratorSpeechArmed = false;
  private narratorSnapshots = new Map<Exclude<TradingMarketCode, 'natural-gas'>, TradingWorkspaceSnapshot>();
  private narratedKeys = new Map<string, number>();
  private narratorToastTimers = new Map<string, ReturnType<typeof setTimeout>>();
  protected chartHistory: TradingWorkspaceSnapshot | null = null;
  protected chartHistoryBusy = false;
  protected chartHistoryMessage = '';
  private historyRequest?: Subscription;
  private resetHistory():void {
    this.historyRequest?.unsubscribe(); this.chartHistory=null; this.chartHistoryBusy=false; this.chartHistoryMessage='';
  }
  protected loadChartHistory():void {
    const market=this.selectedMarket;
    if(!market || !this.workspace || this.chartHistoryBusy || this.chartHistory) return;
    this.chartHistoryBusy=true; this.chartHistoryMessage='';
    this.historyRequest=this.workspaceService.getMarket(market,true).subscribe({
      next:s=>{if(this.selectedMarket!==market || !this.workspace)return;
        this.chartHistory=s;this.chartHistoryBusy=false;this.workspace=this.withHistory(this.workspace);this.refreshView();},
      error:()=>{this.chartHistoryBusy=false;this.chartHistoryMessage='Older history unavailable. Retry when ready.';this.refreshView();}
    });
    this.subscriptions.add(this.historyRequest);
  }
  private withHistory(view:TradingWorkspaceSnapshot):TradingWorkspaceSnapshot {
    const h=this.chartHistory;
    if(!h || h.instrument!==view.instrument || h.exchange!==view.exchange || !view.candles.length ||
      view.chartDisplay || h.chartDisplay)return view;
    const prepend=<T extends {openTimeUtc:string}>(older:T[],live:T[])=>{
      if(!live.length)return older.slice(-7000);
      const first=Date.parse(live[0].openTimeUtc);
      return [...older.filter(c=>Date.parse(c.openTimeUtc)<first),...live].slice(-7000);
    };
    return {
      ...view,
      candles: prepend(h.candles, view.candles),
      futuresVolume: prepend(h.futuresVolume ?? [], view.futuresVolume ?? []),
      historicalChartEntries: mergeChartEntries(h.historicalChartEntries ?? [], view.historicalChartEntries ?? []),
    };
  }
  protected chartTimeframeMinutes = this.readChartTimeframe();
  protected readonly chartTimeframes = [1, 5, 15];
  protected selectedMarket: TradingMarketCode | null = this.marketFromPath();
  protected isAdminRoute = this.adminPath();
  private readonly marketNavigation = (): void => {
    const market = this.marketFromPath();
    const adminRoute = this.adminPath();
    const routeChanged = adminRoute !== this.isAdminRoute;
    this.isAdminRoute = adminRoute;
    if (market === this.selectedMarket) {
      if (routeChanged) this.refreshView();
      return;
    }
    this.selectMarket(market);
  };

  protected readonly status$ = this.statusService.getCurrent().pipe(
    startWith({
      mode: 'Paper' as const,
      liveTradingAvailable: false,
      tradingEnabled: false,
      status: 'Loading',
      observedAtUtc: '',
    }),
    catchError(() =>
      of({
        mode: 'Paper' as const,
        liveTradingAvailable: false,
        tradingEnabled: false,
        status: 'Unavailable',
        observedAtUtc: '',
      }),
    ),
  );

  ngOnInit(): void {
    this.marketClockTimer = setInterval(() => {
      this.marketClockNow = Date.now();
      if(this.user)this.marketReads.update(this.marketViews,this.valuations,this.marketClockNow);
      if(this.user)this.loadValuations();
      this.refreshView();
    }, 1000);
    this.ensureTradeAlertsReady();
    document.addEventListener('pointerdown', this.armTradeAlerts, { once: true, capture: true });
    document.addEventListener('keydown', this.armTradeAlerts, { once: true, capture: true });
    window.addEventListener('popstate', this.marketNavigation);
    this.subscriptions.add(
      this.auth.currentUser().subscribe({
        next: (user) => {
          this.user = user;
          this.checkingSession = false;
          if (user && this.selectedMarket !== null) this.startWorkspace();
          this.refreshView();
        },
        error: () => {
          this.checkingSession = false;
          this.loginError = 'Unable to verify the application session.';
          this.refreshView();
        },
      }),
    );
  }

  ngOnDestroy(): void {
    this.dailyAnalysisRequest?.unsubscribe();
    this.dailyAnalysisSessionsRequest?.unsubscribe();
    this.subscriptions.unsubscribe();
    document.removeEventListener('pointerdown', this.armTradeAlerts, { capture: true });
    document.removeEventListener('keydown', this.armTradeAlerts, { capture: true });
    window.removeEventListener('popstate', this.marketNavigation);
    this.marketTabAlertTimers.forEach((timer) => clearTimeout(timer));
    this.narratorToastTimers.forEach((timer) => clearTimeout(timer));
    if (this.heroZeroPollTimer) clearInterval(this.heroZeroPollTimer);
    if (this.marketClockTimer) clearInterval(this.marketClockTimer);
    if (typeof speechSynthesis !== 'undefined') speechSynthesis.cancel();
    void this.workspaceService.disconnect();
  }

  protected login(): void {
    if (!this.username.trim() || !this.password) return;
    this.ensureTradeAlertsReady();
    this.loginBusy = true;
    this.loginError = '';
    this.subscriptions.add(
      this.auth.login(this.username.trim(), this.password).subscribe({
        next: (user) => {
          this.user = user;
          this.password = '';
          this.loginBusy = false;
          this.startWorkspace();
          this.refreshView();
        },
        error: () => {
          this.password = '';
          this.loginBusy = false;
          this.loginError = 'Sign-in failed. Check your credentials or account lockout status.';
          this.refreshView();
        },
      }),
    );
  }

  protected refreshWorkspace(): void {
    this.loadWorkspace();
    this.loadTokenStatus();
    this.loadKillSwitch();
    this.loadDailyLossOverride();
  }

  protected openMarket(market: TradingMarketCode): void {
    if (market === this.selectedMarket && this.workspace !== null) return;
    const path = market === 'natural-gas' ? '/natural-gas' : `/${market}`;
    window.history.pushState({}, '', path);
    this.selectMarket(market);
  }

  private selectMarket(market: TradingMarketCode | null): void {
    this.resetHistory();
    this.selectedMarket = market;
    this.workspaceError = '';
    this.tradeExitError = '';
    this.workspace = (market && this.user ? this.marketViews.get(market) : null) ?? null;
    this.cachedPreview = !!this.workspace && !this.recentView(this.workspace);
    if (market && this.user) {
      const mark = 'desk:chart-request:' + market;
      performance.clearMarks(mark);
      performance.mark(mark);
      if (!this.workspace || this.cachedPreview) this.loadWorkspace();
      void this.workspaceService.connect(market).catch(() => {
        if (this.selectedMarket !== market) return;
        this.workspaceError = 'Reconnecting live updates automatically; HTTP fallback remains active.';
        this.refreshView();
      });
    }
    this.refreshView();
  }

  private recentView(view: TradingWorkspaceSnapshot): boolean {
    const age = Date.now() - Date.parse(view.observedAtUtc);
    return age >= 0 && age < 10_000;
  }

  protected openControls(): void {
    this.controlsOpen = true;

  }
  protected closeControls(): void { this.controlsOpen = false; }
  protected openNarrator(): void { this.narratorOpen = true; this.ensureTradeAlertsReady(); }
  protected closeNarrator(): void { this.narratorOpen = false; }
  protected setNarratorMode(mode: NarratorMode): void {
    this.narratorMode = mode;
    localStorage.setItem('sarthi.narratorMode', mode);
    this.refreshView();
  }
  protected setNarratorVoiceEnabled(enabled: boolean): void {
    this.narratorVoiceEnabled = enabled;
    localStorage.setItem('sarthi.narratorVoiceEnabled', String(enabled));
    if (!enabled && typeof speechSynthesis !== 'undefined') speechSynthesis.cancel();
    this.refreshView();
  }
  protected toggleNarratorMute(): void {
    this.setNarratorVoiceEnabled(!this.narratorVoiceEnabled);
  }
  protected narratorCategoryEnabled(category: NarratorCategory): boolean {
    return this.enabledNarratorCategories.has(category);
  }
  protected toggleNarratorCategory(category: NarratorCategory): void {
    const next = new Set(this.enabledNarratorCategories);
    if (next.has(category)) next.delete(category); else next.add(category);
    this.enabledNarratorCategories = next;
    localStorage.setItem('sarthi.narratorCategories', JSON.stringify([...next]));
    this.refreshView();
  }
  protected clearNarratorTranscript(): void { this.narratorTranscript = []; this.refreshView(); }
  protected closeNarratorToast(key: string): void {
    const timer = this.narratorToastTimers.get(key);
    if (timer) clearTimeout(timer);
    this.narratorToastTimers.delete(key);
    this.narratorToasts = this.narratorToasts.filter((event) => event.key !== key);
    this.refreshView();
  }
  protected testNarratorVoice(): void {
    this.ensureTradeAlertsReady();
    this.speakNarratorMessage('Sarthi market narrator is ready for index markets.');
  }

  protected preparedMarketName(): string {
    return this.selectedMarket === 'nifty' ? 'Nifty' :
      this.selectedMarket === 'sensex' ? 'Sensex' :
      'Natural Gas Mini Futures';
  }

  protected preparedMarketVenue(): string {
    return this.selectedMarket === 'nifty' ? 'NSE index and options' :
      this.selectedMarket === 'sensex' ? 'BSE index and options' : 'MCX commodity futures';
  }

  private marketFromPath(): TradingMarketCode | null {
    const path = window.location.pathname.toLowerCase().replace(/\/$/, '');
    return path === '/nifty' ? 'nifty' : path === '/sensex' ? 'sensex' :
      path === '/natural-gas' ? 'nifty' : null;
  }

  private adminPath(): boolean {
    return window.location.pathname.toLowerCase().replace(/\/$/, '') === '/admin';
  }

  protected setChartTimeframe(value: number): void {
    if (!this.chartTimeframes.includes(value)) return;
    this.chartTimeframeMinutes = value;
    localStorage.setItem('sarthi.chartTimeframeMinutes', String(value));
  }

  protected executedTrades(view: TradingWorkspaceSnapshot): WorkspaceTradeOverlay[] {
    return view.overlays.filter((overlay) => overlay.fillPrice !== null);
  }

  protected openDeskTrades(view: TradingWorkspaceSnapshot): WorkspaceTradeOverlay[] {
    return view.overlays.filter(trade => trade.fillPrice != null && trade.exitTimeUtc == null &&
      (trade.lifecycleStatus.startsWith('Active') || trade.lifecycleStatus === 'Entry filled'));
  }

  protected showDeskTrade(signalId: string): void {
    this.tradeHistoryOpen = true;
    this.changeDetector.detectChanges();
    const row = document.getElementById('position-' + signalId);
    row?.focus({ preventScroll: true });
    row?.scrollIntoView({ block: 'nearest' });
  }

  protected requestTradeExit(overlay: WorkspaceTradeOverlay): void {
    if (this.cachedPreview || this.selectedMarket === null || !overlay.lifecycleStatus.startsWith('Active')) return;
    const market = this.selectedMarket;
    const key = `${market}:${overlay.signalId}`;
    if (this.requestedTradeExits.has(key)) return;
    if (!window.confirm(`Exit ${compactContractName(overlay)}? This also requests the live exit if the position was mirrored.`)) return;
    this.tradeExitError = '';
    this.requestedTradeExits.add(key);
    this.refreshView();
    this.subscriptions.add(this.workspaceService.requestTradeExit(market, overlay.signalId).subscribe({
      next: () => this.loadWorkspace(),
      error: () => {
        this.requestedTradeExits.delete(key);
        this.tradeExitError = 'Exit request failed. Check the trade status before trying again.';
        this.loadWorkspace();
        this.refreshView();
      },
    }));
  }

  protected compactOptionName(overlay: WorkspaceTradeOverlay): string {
    return compactContractName(overlay);
  }

  protected openLogs(): void {
    this.controlsOpen = false;
    this.logsOpen = true;
  }

  protected closeLogs(): void {
    this.logsOpen = false;
  }

  protected openGrowwPositions(): void {
    this.controlsOpen = false;
    this.growwPositionsOpen = true;
    this.growwPositionsLoading = true;
    this.growwPositionsError = '';
    this.subscriptions.add(this.growwPositionsService.get().subscribe({
      next: (response) => {
        this.growwPositions = response.positions;
        this.growwPositionsObservedAt = response.observedAtUtc;
        this.growwPositionsLoading = false;
        this.refreshView();
      },
      error: () => {
        this.growwPositionsLoading = false;
        this.growwPositionsError = 'Unable to read Groww positions. Confirm today’s token is valid.';
        this.refreshView();
      },
    }));
  }

  protected closeGrowwPositions(): void { this.growwPositionsOpen = false; }

  protected openHeroZero(): void {
    if (this.selectedMarket !== 'nifty' && this.selectedMarket !== 'sensex') return;
    this.heroZeroOpen = true;
    this.loadHeroZero();
    this.heroZeroPollTimer ??= setInterval(() => this.loadHeroZero(), 5000);
  }
  private loadHeroZero(): void {
    if (!this.heroZeroOpen || (this.selectedMarket !== 'nifty' && this.selectedMarket !== 'sensex')) return;
    this.heroZeroLoading = true;
    this.heroZeroError = '';
    this.subscriptions.add(this.heroZeroService.get(this.selectedMarket).subscribe({
      next: value => {
        this.heroZero = value;
        this.heroZeroLoading = false;
        this.refreshView();
      },
      error: () => {
        this.heroZeroLoading = false;
        this.heroZeroError = 'Unable to read the expiry monitor.';
        this.refreshView();
      },
    }));
  }
  protected closeHeroZero(): void {
    this.heroZeroOpen = false;
    if (this.heroZeroPollTimer) clearInterval(this.heroZeroPollTimer);
    this.heroZeroPollTimer = null;
  }

  protected openReport(): void {
    this.controlsOpen = false;
    this.reportOpen=true; this.reportLoading=true; this.reportError='';
    this.subscriptions.add(this.paperReportService.get().subscribe({
      next:value=>{this.report=value;this.reportLoading=false;this.refreshView();},
      error:()=>{this.reportLoading=false;this.reportError='Unable to load paper-trading report.';this.refreshView();},
    }));
  }
  protected closeReport():void { this.reportOpen=false; }
  protected openDailyAnalysis(): void {
    this.dailyAnalysisSessionsRequest?.unsubscribe();
    this.dailyAnalysisRequest?.unsubscribe();
    this.dailyAnalysisOpen = true; this.dailyAnalysisLoading = true;
    this.dailyAnalysisError = ''; this.dailyAnalysis = null;
    this.dailyAnalysisSessionsError = '';
    this.dailyAnalysisDates = [];
    this.dailyAnalysisSessionsRequest = this.paperReportService.getDailySessions().subscribe({
      next: value => {
        this.dailyAnalysisDates = [...new Set(value.dates)].sort();
        this.dailyAnalysisFirstDate = value.earliestDate;
        this.dailyAnalysisLastDate = value.latestDate;
        const selected = this.dailyAnalysisHasSelection ? this.dailyAnalysisDate : this.dailyAnalysisDates.at(-1);
        this.selectDailyAnalysisDate(selected ?? this.dailyAnalysisLastDate);
      },
      error: () => {
        this.dailyAnalysisSessionsError = 'Session list unavailable. Choose a date, or refresh to retry.';
        this.loadDailyAnalysis(this.dailyAnalysisDate);
      },
    });
  }
  protected adjacentDailyAnalysisDate(direction: -1 | 1): string | undefined {
    return direction === -1 ? this.dailyAnalysisDates.filter(date => date < this.dailyAnalysisDate).at(-1)
      : this.dailyAnalysisDates.find(date => date > this.dailyAnalysisDate);
  }
  protected moveDailyAnalysis(direction: -1 | 1): void {
    const date = this.adjacentDailyAnalysisDate(direction);
    if (date) this.selectDailyAnalysisDate(date);
  }
  protected latestDailyAnalysis(): void {
    const date = this.dailyAnalysisDates.at(-1);
    if (date) this.selectDailyAnalysisDate(date);
  }
  protected selectDailyAnalysisDate(date: string): void {
    this.dailyAnalysisRequest?.unsubscribe();
    this.dailyAnalysis = null; this.dailyAnalysisError = ''; this.dailyAnalysisLoading = false;
    this.dailyAnalysisTradesCopied = false; this.dailyAnalysisTradesCopyError = false; this.dailyAnalysisPromptCopied = false;
    this.dailyAnalysisDate = date;
    this.dailyAnalysisHasSelection = true;
    if (!/^\d{4}-\d{2}-\d{2}$/.test(date) || date < this.dailyAnalysisFirstDate || date > this.dailyAnalysisLastDate) {
      this.dailyAnalysisError = 'Choose a valid date within the available year.';
    } else if (!this.dailyAnalysisSessionsError && !this.dailyAnalysisDates.includes(date)) {
      this.dailyAnalysisError = 'No available recorded session for this date. Choose Previous, Next or Latest session. Today’s report opens at 15:15 IST.';
    } else {
      this.loadDailyAnalysis(date);
    }
    this.refreshView();
  }
  private loadDailyAnalysis(date: string): void {
    this.dailyAnalysisLoading = true;
    this.dailyAnalysisRequest = this.paperReportService.getDaily(date).subscribe({
      next: value => {
        if (value.tradingDate === date) this.dailyAnalysis = value;
        else this.dailyAnalysisError = 'The report returned a different date. Refresh to retry.';
        this.dailyAnalysisLoading = false; this.refreshView();
      },
      error: error => { this.dailyAnalysisLoading = false;
        this.dailyAnalysisError = error.status === 409 ? error.error?.message ?? "Today's analysis is available after 3:15 PM IST." : 'Unable to load the session analysis. Try refreshing the report.';
        this.refreshView(); },
    });
  }
  protected closeDailyAnalysis(): void {
    this.dailyAnalysisOpen = false;
    this.dailyAnalysisRequest?.unsubscribe();
    this.dailyAnalysisSessionsRequest?.unsubscribe();
  }
  protected readonly confidenceText=confidenceText;
  protected dailyMarketNet(report: DailyDiagnostics, market: string): number {
    return report.trades.filter(t => t.closedAtUtc && t.market.replace(/[- ]/g, '').toLowerCase() === market.replace(/-/g, ''))
      .reduce((sum, t) => sum + t.netRealisedPnl, 0);
  }
  protected dailyAnalysisPrompt(): string {
    if (!this.dailyAnalysis) return '';
    const p = this.dailyAnalysis;
    return `Review the ${p.tradingDate} IST session using the attached production-backed Daily Analysis. Validate observations against the trade IDs, stop/target outcomes and telemetry. Separate confirmed defects from normal losing trades or missing evidence. Propose narrowly scoped corrections and regression tests; do not edit strategy or deploy until I approve.\n\n`+
      `Closed legs: ${p.summary.completedTradeCount}; wins ${p.summary.wins}; losses ${p.summary.losses}; gross ₹${p.summary.grossPnl.toFixed(2)}; charges ₹${p.summary.costs.toFixed(2)}; net ₹${p.summary.netRealisedPnl.toFixed(2)}. Telemetry ${p.summary.decisionCount}: entry gates ${p.summary.acceptedDecisionCount} passed / ${p.summary.rejectedDecisionCount} blocked; ${p.summary.noSetupDecisionCount ?? 'unknown'} no setup; ${p.summary.informationalDecisionCount ?? 'unknown'} informational; ${p.summary.mirroredDecisionCount ?? 'unknown'} mirrored. These are events, not unique setups or trades.\n`+
      p.trades.map(t => `${t.market} ${t.symbol} ${t.openedAtUtc}→${t.closedAtUtc ?? 'open'}: ${t.exitReason ?? 'open'}, net ₹${t.netRealisedPnl.toFixed(2)}; peak ₹${t.maximumFavourableExcursion ?? 'unavailable'} at ${t.maximumFavourableExcursionAtUtc ?? 'time unavailable'}, adverse ₹${t.maximumAdverseExcursion ?? 'unavailable'} at ${t.maximumAdverseExcursionAtUtc ?? 'time unavailable'}; ${t.excursionCoverage ?? 'coverage unavailable'} (${t.excursionSampleCount ?? 0} observations) · ${confidenceText(t.entryConfidence)} [${t.tradeId}]`).join('\n')+
      `\nSystem health by index: ${p.engineHealth?.length ? JSON.stringify(p.engineHealth) : 'Unverified'}. Review failures even when trades completed. Counts include retries and overlapping observations, not confirmed missed trades. Distinguish engine times from decision candles; convert UTC to IST.\n`+
      `\nRegular paper strategy review: ${JSON.stringify(p.strategyReview ?? null)}. Groupings overlap. Do not add them. Distinguish advisory size from approved and filled units. Check re-entries after wins and same-side exposure. Do not infer avoidable losses.\n`+
      `\nProtection receipts: ${JSON.stringify(p.trades.map(t => ({tradeId:t.tradeId,exitReason:t.exitReason,receipts:t.protectionReceipts ?? []})))}\n`+
      `\nTelemetry outcomes (includes informational records): ${JSON.stringify(p.summary.outcomes)}\n`+
      `\nOutcome attribution (gross peaks are diagnostic; follow-ups are not simulated fills): ${JSON.stringify(p.profitReview ?? null)}\n`+
      `\n\nTelemetry limitations: ${p.telemetryWarnings.join(' | ') || 'none reported'}`;
  }
  protected dailyAnalysisFlags(a: DailyDiagnostics): string[] {
    const flags: string[] = [];
    if (a.summary.completedTradeCount === 0) flags.push('No completed trades were persisted for this date; inspect the decision funnel and feed status before concluding the strategy missed a move.');
    if (a.summary.decisionCount === 0) flags.push('No persisted strategy decisions were found. This can indicate missing decision telemetry or an inactive evaluation loop.');
    if (a.summary.rejectedDecisionCount > 0) {
      const leading = Object.entries(a.summary.outcomes).sort((left, right) => right[1] - left[1]).slice(0, 3);
      flags.push(`Entry gate events: ${a.summary.acceptedDecisionCount} passed / ${a.summary.rejectedDecisionCount} blocked—not unique setups. Most common telemetry outcomes (including informational): ${leading.map(([name, count]) => `${name} (${count})`).join(', ') || 'not available'}.`);
    }
    if (a.summary.costs > 0) flags.push(`Recorded charges were ₹${a.summary.costs.toFixed(2)}; compare gross and net results because costs can erase a small gross edge.`);
    const withMfe = a.trades.filter(t => t.maximumFavourableExcursion !== null);
    const incompletePath = a.trades.filter(t => t.closedAtUtc &&
      (t.excursionCoverage?.includes('unavailable') || t.excursionCoverage?.includes('earlier path unavailable')));
    if (incompletePath.length > 0) flags.push(`Intratrade peak/adverse coverage is incomplete for ${incompletePath.length} trade(s); displayed values use only the available samples and cannot reconstruct unsampled history.`);
    const givebacks = withMfe.filter(t => t.maximumFavourableExcursion! > Math.max(0, t.grossPnl));
    if (givebacks.length) flags.push(`${givebacks.length} trade(s) exited below their recorded peak favourable excursion; review the trade rows and linked decision trail to distinguish ordinary pullback from thesis failure.`);
    if (a.trades.some(t => !t.signalId)) flags.push('At least one trade has no linked signal ID; research-candidate linkage is incomplete for those rows.');
    if (a.feeds.some(feed => !feed.isAvailable)) flags.push(`At least one recorded feed is unavailable (${a.feeds.filter(feed => !feed.isAvailable).map(feed => feed.provider).join(', ')}).`);
    if (a.summary.lastCandleAtUtc) flags.push(`Last recorded candle: ${new Date(a.summary.lastCandleAtUtc).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata' })} IST; compare against the expected session close.`);
    return flags.length ? flags : ['No obvious data-quality or outcome flags detected in the fields returned. This is not a strategy-performance certification.'];
  }
  protected async copyDailyAnalysisPrompt(): Promise<void> {
    await navigator.clipboard.writeText(this.dailyAnalysisPrompt());
    this.dailyAnalysisPromptCopied = true;
    setTimeout(() => { this.dailyAnalysisPromptCopied = false; this.refreshView(); }, 2500);
  }
  protected async copyDailyAnalysisTrades(): Promise<void> {
    const analysis = this.dailyAnalysis;
    if (!analysis || analysis.trades.length === 0) return;
    try {
      await navigator.clipboard.writeText(buildDailyAnalysisTradesTsv(analysis.tradingDate, analysis.trades));
      this.dailyAnalysisTradesCopied = true;
      this.dailyAnalysisTradesCopyError = false;
    } catch {
      this.dailyAnalysisTradesCopied = false;
      this.dailyAnalysisTradesCopyError = true;
    }
    this.refreshView();
    setTimeout(() => {
      this.dailyAnalysisTradesCopied = false;
      this.dailyAnalysisTradesCopyError = false;
      this.refreshView();
    }, 2500);
  }
  protected openPnlReport():void { this.controlsOpen=false; this.pnlReportOpen=true; }
  protected closePnlReport():void { this.pnlReportOpen=false; }
  protected searchPnl():void {
    if (!this.pnlFrom || !this.pnlTo || this.pnlFrom > this.pnlTo) {
      this.pnlReportError='Select a valid From and To date range.'; return;
    }
    this.pnlReportLoading=true; this.pnlReportError=''; this.pnlSummary=null;
    this.subscriptions.add(this.paperReportService.getPnlSummary(this.pnlFrom,this.pnlTo,this.pnlMarket).subscribe({
      next:value=>{this.pnlSummary=value;this.pnlReportLoading=false;this.refreshView();},
      error:()=>{this.pnlReportLoading=false;this.pnlReportError='Unable to load the P&L report.';this.refreshView();},
    }));
  }
  protected marketReportName(market:string):string {
    return market==='nifty' ? 'Nifty' : market==='sensex' ? 'Sensex' :
      'Natural Gas';
  }
  private isoDateDaysAgo(days:number):string {
    const value=new Date(Date.now()-days*86400000);
    return new Intl.DateTimeFormat('en-CA',{timeZone:'Asia/Kolkata',year:'numeric',month:'2-digit',day:'2-digit'}).format(value);
  }
  protected filteredTrades():PaperTradeHistoryItem[] {
    const value=this.tradeFilter.trim().toLowerCase();
    return !value ? this.report?.trades || [] : (this.report?.trades || []).filter(trade=>
      [trade.contract,trade.direction,trade.exitReason,trade.strategy].some(field=>field.toLowerCase().includes(value)));
  }
  protected exportTrades():void {
    const header='Contract,Direction,Quantity,Entry,Exit,NetPnL,TotalCharges,Brokerage,STT,GST,Reason,EntryTimeUTC,ExitTimeUTC';
    const lines=this.filteredTrades().map(t=>[t.contract,t.direction,t.quantity,t.entryPrice,t.exitPrice,t.realisedPnl,t.costs.total,t.costs.brokerage,t.costs.securitiesTransactionTax,t.costs.goodsAndServicesTax,t.exitReason,t.signalTimeUtc,t.exitTimeUtc].join(','));
    const url=URL.createObjectURL(new Blob([[header,...lines].join('\n')],{type:'text/csv'}));
    const anchor=document.createElement('a'); anchor.href=url; anchor.download='paper-trades.csv'; anchor.click(); URL.revokeObjectURL(url);
  }

  protected operationalAlerts(view:TradingWorkspaceSnapshot):string[] {
    const alerts:string[]=[];
    if (!this.tokenStatus.isConfigured || this.tokenStatus.isExpired) alerts.push('Groww token requires attention.');
    if (!view.isFresh) alerts.push(`${view.instrument} market data is stale or disconnected.`);
    if (view.paperAutomation.status==='PositionUnmonitored') alerts.push('Open paper position quote is unavailable.');
    if (view.paperAutomation.status==='ReconciliationRequired') alerts.push('Paper broker reconciliation requires attention.');
    if (this.killSwitchActive) alerts.push('Emergency kill switch is active.');
    return alerts;
  }

  protected latestOperationalReport(view:TradingWorkspaceSnapshot):OperationalAutomationReport|null {
    return [...(view.operationalReports ?? [])]
      .sort((left,right)=>new Date(right.generatedAtUtc).getTime()-new Date(left.generatedAtUtc).getTime())[0] ?? null;
  }

  protected setKillSwitch(active: boolean): void {
    if (this.killSwitchBusy) return;
    this.killSwitchRevision++;
    this.killSwitchBusy = true;
    this.killSwitchMessage = '';
    const reason = active ? 'Administrator emergency stop from dashboard.' :
      'Administrator reviewed system state and cleared emergency stop.';
    this.subscriptions.add(this.paperRisk.setKillSwitch(active, reason).subscribe({
      next: (status) => {
        this.killSwitchActive = status.active;
        this.killSwitchBusy = false;
        this.killSwitchMessage = active ? 'Kill switch activated.' : 'Kill switch cleared.';
        this.loadWorkspace();
        this.refreshView();
      },
      error: () => {
        this.killSwitchBusy = false;
        this.killSwitchActive = null;
        this.killSwitchMessage = 'Unable to confirm the paper kill switch.';
        this.refreshView();
      },
    }));
  }

  protected setDailyLossOverride(active: boolean): void {
    this.dailyLossOverrideBusy = true;
    this.dailyLossOverrideMessage = '';
    const reason = active
      ? 'Administrator allowed paper entries beyond the daily loss limit for this session.'
      : 'Administrator restored the paper daily loss limit for this session.';
    this.subscriptions.add(this.paperRisk.setDailyLossOverride(active, reason).subscribe({
      next: (status) => {
        this.dailyLossOverrideActive = status.active;
        this.dailyLossOverrideBusy = false;
        this.dailyLossOverrideMessage = active
          ? 'Daily loss limit ignored for today.'
          : 'Daily loss limit restored.';
        this.loadWorkspace();
        this.refreshView();
      },
      error: () => {
        this.dailyLossOverrideBusy = false;
        this.dailyLossOverrideMessage = 'Unable to change the daily loss override.';
        this.refreshView();
      },
    }));
  }

  protected openTokenForm(): void {
    this.showTokenForm = true;
    this.tokenError = '';
    this.tokenSuccess = '';
  }

  protected saveGrowwToken(): void {
    const token = this.growwAccessToken.trim();
    if (token.length < 20) {
      this.tokenError = 'Enter the complete Groww access token.';
      return;
    }

    this.tokenBusy = true;
    this.tokenError = '';
    this.tokenSuccess = '';
    this.subscriptions.add(
      this.growwTokenService.store(token).subscribe({
        next: (response) => {
          this.growwAccessToken = '';
          this.tokenStatus = response.token;
          this.tokenBusy = false;
          this.showTokenForm = false;
          const sync = response.instrumentSynchronization;
          this.tokenSuccess = sync
            ? `Today’s Groww token is protected and instruments are synchronised (${sync.inserted} added, ${sync.updated} refreshed).`
            : 'Today’s Groww token is protected. Instrument synchronisation still needs attention.';
          this.tokenError = response.instrumentSynchronizationError ?? '';
          this.loadWorkspace();
          this.refreshView();
        },
        error: () => {
          this.growwAccessToken = '';
          this.tokenBusy = false;
          this.tokenError = 'The token could not be stored. Confirm it is complete and try again.';
          this.refreshView();
        },
      }),
    );
  }

  protected synchronizeInstruments(): void {
    this.instrumentSyncBusy = true;
    this.tokenError = '';
    this.tokenSuccess = '';
    this.subscriptions.add(this.growwTokenService.synchronizeInstruments().subscribe({
      next: (result) => {
        this.instrumentSyncBusy = false;
        this.tokenSuccess = `Groww instruments synchronised (${result.inserted} added, ${result.updated} refreshed). The live feed will reconnect automatically.`;
        this.loadWorkspace();
        this.refreshView();
      },
      error: () => {
        this.instrumentSyncBusy = false;
        this.tokenError = 'Instrument synchronisation failed. Confirm the Groww token is current and try again.';
        this.refreshView();
      },
    }));
  }

  private startWorkspace(): void {
    this.subscriptions.add(this.workspaceService.valuations$().subscribe(value=>this.acceptValuation(value)));
    this.subscriptions.add(this.workspaceService.indexQuotes$().subscribe(value=>this.acceptIndexQuote(value)));
    this.loadValuations();
    this.loadTokenStatus();
    this.loadKillSwitch();
    this.loadDailyLossOverride();
    if (this.selectedMarket !== null) this.loadWorkspace();
    this.subscriptions.add(
      this.workspaceService.updates$().subscribe((snapshot) => {
        const market = marketCodeForSnapshot(snapshot);
        this.acceptView(market,snapshot,true);
      }),
    );
    void this.workspaceService.connect(this.selectedMarket ?? 'nifty').catch(() => {
      this.workspaceError =
        'Reconnecting live updates automatically; HTTP fallback remains active.';
      this.refreshView();
    });
  }

  private loadKillSwitch(): void {
    if (this.killSwitchBusy) return;
    const revision = ++this.killSwitchRevision;
    this.subscriptions.add(this.paperRisk.getKillSwitch().subscribe({
      next: (status) => {
        if (revision !== this.killSwitchRevision) return;
        this.killSwitchMessage = '';
        this.killSwitchActive = status.active;
        this.refreshView();
      },
      error: () => {
        if (revision !== this.killSwitchRevision) return;
        this.killSwitchActive = null;
        this.killSwitchMessage = 'Kill-switch state is unavailable.';
        this.refreshView();
      },
    }));
  }

  private loadDailyLossOverride(): void {
    this.subscriptions.add(this.paperRisk.getDailyLossOverride().subscribe({
      next: (status) => {
        this.dailyLossOverrideActive = status.active;
        this.refreshView();
      },
      error: () => {
        this.dailyLossOverrideMessage = 'Daily loss override state is unavailable.';
        this.refreshView();
      },
    }));
  }

  private loadTokenStatus(): void {
    this.tokenStatusLoading = true;
    this.subscriptions.add(
      this.growwTokenService.getStatus().subscribe({
        next: (status) => {
          this.tokenStatus = status;
          this.tokenStatusLoading = false;
          this.tokenError = '';
          this.refreshView();
        },
        error: () => {
          this.tokenStatusLoading = false;
          this.tokenError = 'Unable to read Groww token status. You can still add today’s token.';
          this.refreshView();
        },
      }),
    );
  }

  private acceptView(market:TradingMarketCode,snapshot:TradingWorkspaceSnapshot,notify:boolean):void {
    if (!this.user) return;
    const prior=this.marketViews.get(market);
    // A slower HTTP response must not roll back a later push (including position status).
    const older=!!prior && Date.parse(snapshot.observedAtUtc)<Date.parse(prior.observedAtUtc);
    const merged=older ? prior : mergeWorkspaceSnapshot(prior??null,snapshot);
    const view=applyWorkspaceValuation({...merged,indexQuote:this.indexQuotes.get(market)},this.valuations.get(market));
    this.marketViews.set(market,view);
    this.marketReads.update(this.marketViews,this.valuations,this.marketClockNow);
    if (!older) this.completedPortfolio.update(market,snapshot);
    if(notify && !older){this.processMarketNarrator(market,view);this.detectTradeAlerts(market,view);}
    if(this.selectedMarket!==market){this.refreshView();return;}
    this.workspace=this.withHistory(view);
    if (!older) this.cachedPreview=false;
    this.workspaceError='';
    this.refreshView();
  }

  private acceptValuation(value:WorkspaceValuationSnapshot):void {
    if(!this.user || !isDeskMarket(value.market))return;
    if(value.indexQuote)this.acceptIndexQuote(value.indexQuote);
    const prior=this.valuations.get(value.market);
    const read=Date.parse(value.readAtUtc), observed=Date.parse(value.observedAtUtc);
    if(!Number.isFinite(read+observed) || (prior && (Date.parse(prior.readAtUtc)>read ||
      (Date.parse(prior.readAtUtc)===read && Date.parse(prior.observedAtUtc)>=observed))))return;
    this.valuations.set(value.market,value);
    this.marketReads.observe(value);
    const market=value.market as TradingMarketCode, view=this.marketViews.get(market);
    if(view){const next=applyWorkspaceValuation(view,value);this.marketViews.set(market,next);
      if(this.selectedMarket===market)this.workspace=this.withHistory(next);}
    this.marketReads.update(this.marketViews,this.valuations,this.marketClockNow);
    this.refreshView();
  }
  private acceptIndexQuote(value:WorkspaceIndexQuote):void {
    if(!this.user || !isDeskMarket(value.market))return;
    const source=Date.parse(value.sourceAtUtc),receipt=Date.parse(value.receivedAtUtc),now=Date.now();
    if(!Number.isFinite(source+receipt+value.price) || value.price<=0 || source>receipt || receipt>now+2000)return;
    const prior=this.indexQuotes.get(value.market);
    if(prior && (source<Date.parse(prior.sourceAtUtc) || source===Date.parse(prior.sourceAtUtc) && receipt<=Date.parse(prior.receivedAtUtc)))return;
    this.indexQuotes.set(value.market,value);
    const market=value.market as TradingMarketCode, view=this.marketViews.get(market);
    if(view){const next={...view,indexQuote:value};this.marketViews.set(market,next);
      if(this.selectedMarket===market)this.workspace=this.workspace ? {...this.workspace,indexQuote:value} : next;}
    this.marketReads.update(this.marketViews,this.valuations,this.marketClockNow);
    this.refreshView();
  }
  private loadValuations():void {
    if(!this.user)return;
    for(const market of deskMarkets){
      const now=Date.now(), last=this.valuations.get(market);
      if(!valuationPollDue(this.valuationRequests.has(market),this.valuationAttempts.get(market),last,now,this.indexQuotes.get(market)??null))continue;
      this.valuationAttempts.set(market,now);this.valuationRequests.add(market);
      this.subscriptions.add(this.workspaceService.getValuation(market).pipe(finalize(()=>this.valuationRequests.delete(market)))
        .subscribe({next:value=>this.acceptValuation(value),error:()=>{/* Original quote clocks expire on the existing UI timer. */}}));
    }
  }
  private loadWorkspace(requestedMarket:TradingMarketCode|null=this.selectedMarket): void {
    if(!isDeskMarket(requestedMarket) || !this.user || this.pendingViews.has(requestedMarket))return;
    this.pendingViews.add(requestedMarket);
    this.subscriptions.add(
      this.workspaceService.getMarket(requestedMarket).pipe(finalize(()=>this.pendingViews.delete(requestedMarket))).subscribe({
        next: (snapshot) => {
          this.acceptView(requestedMarket,snapshot,this.selectedMarket===requestedMarket);
          if(!this.primedMarkets){
            this.primedMarkets=true;
            for(const m of deskMarkets){
              if(!this.marketViews.has(m))this.loadWorkspace(m);
            }
          }
        },
        error: (error) => {
          if (error?.status === 401) {
            this.user = null;
            this.marketViews.clear();
            this.marketReads=new MarketReads();
            this.valuations.clear();
            this.indexQuotes.clear();
            this.valuationAttempts.clear();
            this.completedPortfolio.clear();
            this.workspace = null;
            this.cachedPreview = false;
            this.primedMarkets = false;
            void this.workspaceService.disconnect();
            this.refreshView();
            return;
          }
          if (this.selectedMarket !== requestedMarket) return;
          this.workspaceError = `Unable to load the protected ${this.preparedMarketName()} workspace.`;
          this.refreshView();
        },
      }),
    );
  }

  private refreshView(): void {
    this.changeDetector.markForCheck();
  }

  protected marketTabAlert(market: TradingMarketCode): TradeAlertKind | null {
    return this.marketTabAlerts.get(market) ?? null;
  }

  protected marketDataAgeSeconds(view: TradingWorkspaceSnapshot): number | null {
    if (!view.lastMarketTimestampUtc) return null;
    return Math.max(0, Math.floor((this.marketClockNow - Date.parse(view.lastMarketTimestampUtc)) / 1000));
  }

  protected marketDataAgeLabel(view: TradingWorkspaceSnapshot): string {
    const seconds = this.marketDataAgeSeconds(view);
    if (seconds === null || !Number.isFinite(seconds)) return 'Unavailable';
    return seconds < 60 ? `${seconds}s` : `${Math.floor(seconds / 60)}m ${String(seconds % 60).padStart(2, '0')}s`;
  }

  private detectTradeAlerts(market: TradingMarketCode, snapshot: TradingWorkspaceSnapshot): void {
    const trades = snapshot.overlays.filter((overlay) => overlay.fillPrice !== null);
    if (!this.initializedTradeMarkets.has(market)) {
      trades.forEach((trade) => this.tradeStates.set(`${market}:${trade.signalId}`, trade.lifecycleStatus));
      this.initializedTradeMarkets.add(market);
      return;
    }
    for (const trade of trades) {
      const key = `${market}:${trade.signalId}`;
      const alert = tradeAlertTransition(this.tradeStates.get(key), trade.lifecycleStatus);
      if (alert) {
        this.flashMarketTab(market, alert);
      }
      this.tradeStates.set(key, trade.lifecycleStatus);
    }
  }

  private flashMarketTab(market: TradingMarketCode, kind: TradeAlertKind): void {
    const existing = this.marketTabAlertTimers.get(market);
    if (existing) clearTimeout(existing);
    this.marketTabAlerts.set(market, kind);
    this.marketTabAlertTimers.set(market, setTimeout(() => {
      this.marketTabAlerts.delete(market);
      this.marketTabAlertTimers.delete(market);
      this.refreshView();
    }, 10000));
    this.refreshView();
  }

  private ensureTradeAlertsReady(): void {
    this.narratorSpeechArmed = true;
    if (typeof speechSynthesis !== 'undefined') speechSynthesis.resume();
  }

  private processMarketNarrator(market: TradingMarketCode, snapshot: TradingWorkspaceSnapshot): void {
    if (market === 'natural-gas') return;
    const previous = this.narratorSnapshots.get(market);
    this.narratorSnapshots.set(market, snapshot);
    if (!previous) return;
    const events = selectHighSignalNarratorEvents(buildMarketNarratorEvents(market, previous, snapshot))
      .filter((event) => this.enabledNarratorCategories.has(event.category))
      .filter((event) => !this.narratedKeys.has(event.key));
    if (!events.length) return;
    const timestamp = Date.now();
    for (const event of events) {
      this.narratedKeys.set(event.key, timestamp);
      this.narratorTranscript.unshift(event);
      this.showNarratorToast(event);
      if (this.shouldSpeakNarratorEvent(event)) this.speakNarratorMessage(event.message, event.priority === 'critical');
    }
    this.narratorTranscript = this.narratorTranscript.slice(0, 150);
    if (this.narratedKeys.size > 1000) {
      const cutoff = timestamp - 24 * 60 * 60 * 1000;
      for (const [key, observed] of this.narratedKeys) if (observed < cutoff) this.narratedKeys.delete(key);
    }
    this.refreshView();
  }

  private showNarratorToast(event: MarketNarratorEvent): void {
    this.narratorToasts = [event, ...this.narratorToasts.filter((item) => item.key !== event.key)].slice(0, 4);
    const visibleKeys = new Set(this.narratorToasts.map((item) => item.key));
    for (const [key, timer] of this.narratorToastTimers) {
      if (!visibleKeys.has(key)) { clearTimeout(timer); this.narratorToastTimers.delete(key); }
    }
    const existing = this.narratorToastTimers.get(event.key);
    if (existing) clearTimeout(existing);
    this.narratorToastTimers.set(event.key, setTimeout(() => this.closeNarratorToast(event.key), 15000));
  }

  private shouldSpeakNarratorEvent(event: MarketNarratorEvent): boolean {
    if (!this.narratorVoiceEnabled || !this.narratorSpeechArmed || this.narratorMode === 'quiet') return false;
    if (this.narratorMode === 'learning') return true;
    return event.category === 'trade' || (event.category === 'risk-system' && ['warning', 'critical'].includes(event.priority));
  }

  private speakNarratorMessage(message: string, interrupt = false): void {
    if (!this.narratorVoiceEnabled || typeof speechSynthesis === 'undefined' || typeof SpeechSynthesisUtterance === 'undefined') return;
    if (interrupt) speechSynthesis.cancel();
    const utterance = new SpeechSynthesisUtterance(message);
    utterance.rate = 0.96;
    utterance.pitch = 1;
    utterance.volume = 1;
    utterance.lang = 'en-IN';
    speechSynthesis.speak(utterance);
  }

  private readNarratorMode(): NarratorMode {
    const value = localStorage.getItem('sarthi.narratorMode');
    return value === 'quiet' || value === 'essential' || value === 'learning' ? value : 'learning';
  }

  private readNarratorVoiceEnabled(): boolean {
    return localStorage.getItem('sarthi.narratorVoiceEnabled') !== 'false';
  }

  private readNarratorCategories(): Set<NarratorCategory> {
    try {
      const stored = JSON.parse(localStorage.getItem('sarthi.narratorCategories') ?? '[]') as NarratorCategory[];
      const valid = new Set(narratorCategories.map((category) => category.id));
      const selected = stored.filter((category) => valid.has(category));
      if (selected.length) return new Set(selected);
    } catch { /* Fall back to every category. */ }
    return new Set(narratorCategories.map((category) => category.id));
  }

  private readChartTimeframe(): number {
    const value = Number(localStorage.getItem('sarthi.chartTimeframeMinutes'));
    return [1, 5, 15].includes(value) ? value : 5;
  }
}

export function buildDailyAnalysisTradesTsv(
  tradingDate: string,
  trades: DailyDiagnostics['trades'],
): string {
  const formatMoney = (value: number | null): string =>
    value === null ? '—' : `₹${new Intl.NumberFormat('en-IN', {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2,
    }).format(value)}`;
  const formatTime = (value: string | null): string => {
    if (!value) return 'time unavailable';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return 'time unavailable';
    const time = new Intl.DateTimeFormat('en-GB', {
      timeZone: 'Asia/Kolkata',
      hour: '2-digit',
      minute: '2-digit',
      second: '2-digit',
      hour12: false,
    }).format(date);
    return `${time} IST`;
  };
  const cell = (value: string): string => `"${value.replace(/"/g, '""').replace(/[\r\n]+/g, ' ')}"`;
  const headers = [
    'Market / contract', 'Entry → exit', 'Exit reason', 'Gross', 'Costs', 'Net',
    'Peak profit', 'Max adverse', 'Entry confidence',
  ];
  const rows = trades.map((trade) => [
    `${trade.market} · ${trade.symbol} · ${trade.strategy} · ${trade.direction} · ${trade.quantity} qty`,
    `${formatTime(trade.openedAtUtc)} → ${trade.closedAtUtc ? formatTime(trade.closedAtUtc) : 'Open'}`,
    trade.exitReason ?? 'Open',
    formatMoney(trade.grossPnl),
    formatMoney(trade.costs),
    formatMoney(trade.netRealisedPnl),
    `${formatMoney(trade.maximumFavourableExcursion)} at ${formatTime(trade.maximumFavourableExcursionAtUtc)}`,
    `${formatMoney(trade.maximumAdverseExcursion)} at ${formatTime(trade.maximumAdverseExcursionAtUtc)} · ${trade.excursionCoverage || 'coverage unavailable'} · ${trade.excursionSampleCount ?? 0} observations`,
    confidenceText(trade.entryConfidence),
  ]);
  return [
    `Daily Analysis — ${tradingDate} IST`,
    headers.map(cell).join('\t'),
    ...rows.map((row) => row.map(cell).join('\t')),
  ].join('\r\n');
}
