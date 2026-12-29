import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Component, Input } from '@angular/core';
import { NEVER, Subject, of } from 'rxjs';
import { App, buildDailyAnalysisTradesTsv } from './app';
import { AuthService, CurrentUser } from './auth.service';
import { GrowwTokenService } from './groww-token.service';
import { TradingWorkspaceService } from './trading-workspace.service';
import { PaperRiskService } from './paper-risk.service';
import { NiftyChartComponent } from './nifty-chart.component';
import { LiveProtectionMonitorComponent } from './live-protection-monitor.component';
import { TradingWorkspaceSnapshot } from './trading-workspace';
import { WorkspaceValuationSnapshot } from './workspace-valuation';
import { sessionKey } from './chart-overlays';
import { DailyDiagnostics } from './paper-report.service';
import { DailyStrategyReviewComponent } from './daily-strategy-review.component';

type DailyNavigation = {
  openDailyAnalysis():void; closeDailyAnalysis():void; selectDailyAnalysisDate(date:string):void;
  moveDailyAnalysis(direction:-1|1):void; latestDailyAnalysis():void;
  adjacentDailyAnalysisDate(direction:-1|1):string|undefined;
  dailyAnalysisDate:string; dailyAnalysis:DailyDiagnostics|null; dailyAnalysisError:string;
  dailyAnalysisSessionsError:string; dailyAnalysisLoading:boolean;
  dailyAnalysisTradesCopied:boolean; dailyMarketNet(report:DailyDiagnostics, market:string):number;
};

@Component({ selector: 'app-nifty-chart', standalone: true, template: '<ng-content />' })
class MockNiftyChartComponent {
  @Input() desk?:import('./strategy-panel').StrategyDesk;
  @Input() panelOpen=true;
  @Input() marketRead?:import('./market-read').MarketRead;
  @Input() displayNow=0;
  @Input({ required: true }) snapshot!: TradingWorkspaceSnapshot;
  @Input() timeframeMinutes = 5;
  @Input() terminal = false;
  @Input() controlsOpen = false;
}

@Component({selector:'app-live-protection-monitor',template:''})
class MockProtectionMonitor {}
describe('App', () => {
  beforeEach(async () => {
    window.history.replaceState({}, '', '/nifty');
    TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.overrideComponent(App, {
      remove: { imports: [NiftyChartComponent,LiveProtectionMonitorComponent] },
      add: { imports: [MockNiftyChartComponent,MockProtectionMonitor] },
    });
    await TestBed.compileComponents();
  });

  it('copies all displayed trade columns with strategy, size, excursion times and coverage', () => {
    const tsv = buildDailyAnalysisTradesTsv('2026-10-26', [{
      market: 'NIFTY', tradeId: 'trade-1', symbol: 'NIFTY26OCT25000CE',
      strategy: 'Core', direction: 'Buy', quantity: 10, entryPrice: 125,
      exitOrCurrentPrice: 140, openedAtUtc: '2026-10-26T03:00:00Z',
      closedAtUtc: '2026-10-26T03:05:00Z', exitReason: 'Target',
      grossPnl: 1234.5, costs: 24.25, netRealisedPnl: 1210.25,
      maximumFavourableExcursion: 1550, maximumFavourableExcursionAtUtc: '2026-10-26T03:03:00Z',
      maximumAdverseExcursion: 325, maximumAdverseExcursionAtUtc: '2026-10-26T03:01:00Z',
      excursionCoverage: 'Persisted quote observations', excursionSampleCount: 91, signalId: 'signal-1',
    }]);

    const lines = tsv.split('\r\n');
    expect(lines[0]).toBe('Daily Analysis — 2026-10-26 IST');
    expect(lines[1].split('\t')).toHaveLength(9);
    expect(lines[2].split('\t')).toHaveLength(9);
    expect(tsv).toContain('NIFTY · NIFTY26OCT25000CE · Core · Buy · 10 qty');
    expect(tsv).toContain('08:30:00 IST → 08:35:00 IST');
    expect(tsv).toContain('₹1,234.50');
    expect(tsv).toContain('₹1,550.00 at 08:33:00 IST');
    expect(tsv).toContain('₹325.00 at 08:31:00 IST · Persisted quote observations · 91 observations');
  });

  function dailyNavigation() {
    const fixture = TestBed.createComponent(App);
    const app = fixture.componentInstance as unknown as DailyNavigation;
    const http = TestBed.inject(HttpTestingController);
    app.openDailyAnalysis();
    http.expectOne('/api/market-analysis/daily/sessions').flush({
      dates:['2026-11-30','2026-11-26','2026-11-27','2026-11-27'], earliestDate:'2025-11-29',latestDate:'2026-11-30'
    });
    return {app,http,fixture};
  }

  it('keeps strategy evidence in the daily prompt and distinguishes an unknown overlap from none', () => {
    const {http,fixture} = dailyNavigation();
    const bucket = {name:'Sensex · After win',trades:1,wins:0,losses:1,gross:-120,costs:30,net:-150,worstNet:-150};
    const review = {regular:bucket, other:{...bucket,trades:0,net:0},bySetup:[],bySequence:[bucket],byExposure:[],
      sizeMismatches:1,unverifiedSizes:0,fullDespiteSuggestionCount:1,entries:[{tradeId:'a',symbol:'SENSEXCE',alreadyOpen:null,
        sequence:'After win',advisoryFraction:0.5,approvedUnits:60,filledUnits:30,sizeStatus:'Mismatch'}]};
    http.expectOne('/api/market-analysis/daily?date=2026-11-30').flush({
      tradingDate:'2026-11-30', trades:[], telemetryWarnings:[], strategyReview:review,
      summary:{completedTradeCount:1, grossPnl:-120, costs:30, netRealisedPnl:-150}
    });
    expect(fixture.componentInstance['dailyAnalysisPrompt']()).toContain(JSON.stringify(review));
    const panel = TestBed.createComponent(DailyStrategyReviewComponent);
    panel.componentRef.setInput('review',review);
    panel.detectChanges();
    const content = panel.nativeElement.textContent;
    expect(content).toContain('1 full size despite smaller suggestion');
    for (const value of ['After win','-150.00','50%','Mismatch','Unverified']) expect(content).toContain(value);
  });

  it('includes system failures in the copied review even with completed trades', () => {
    const {http,fixture} = dailyNavigation();
    const health = ['nifty','sensex'].map(market => ({
      market, status:'Attention', coverageWarning:null, observations:2,
      issues:[{code:'53300',count:2,phase:'PositionManagement',firstAtUtc:'2026-11-30T04:00:00Z'}]
    }));
    http.expectOne('/api/market-analysis/daily?date=2026-11-30').flush({
      tradingDate:'2026-11-30', trades:[], telemetryWarnings:[], engineHealth:health,
      summary:{completedTradeCount:1, grossPnl:300, costs:50, netRealisedPnl:250}
    });
    const prompt = fixture.componentInstance['dailyAnalysisPrompt']();
    expect(prompt).toContain(JSON.stringify(health));
    expect(prompt).toContain('not confirmed missed trades');
    expect(prompt).toContain('net ₹250.00');
  });

  it('opens the latest recorded session, skips absent days, and cancels obsolete report loads', () => {
    const {app,http,fixture} = dailyNavigation();
    const latest = http.expectOne('/api/market-analysis/daily?date=2026-11-30');
    expect(app.dailyAnalysisDate).toBe('2026-11-30');
    expect(app.adjacentDailyAnalysisDate(1)).toBeUndefined();
    app.moveDailyAnalysis(-1);
    expect(latest.cancelled).toBe(true);
    expect(app.dailyAnalysisDate).toBe('2026-11-27');
    http.expectOne('/api/market-analysis/daily?date=2026-11-27').flush({tradingDate:'2026-11-27',trades:[]});
    expect(app.dailyAnalysis?.trades).toEqual([]); // Zero-trade sessions are still navigable.
    app.dailyAnalysisTradesCopied = true;
    app.moveDailyAnalysis(-1);
    expect(app.dailyAnalysis).toBeNull();
    expect(app.dailyAnalysisTradesCopied).toBe(false);
    expect(app.adjacentDailyAnalysisDate(-1)).toBeUndefined();
    const first = http.expectOne('/api/market-analysis/daily?date=2026-11-26');
    app.latestDailyAnalysis();
    expect(first.cancelled).toBe(true);
    const next = http.expectOne('/api/market-analysis/daily?date=2026-11-30');
    app.closeDailyAnalysis();
    expect(next.cancelled).toBe(true);
    fixture.destroy(); http.verify();
  });

  it('clears the report for missing, invalid or future dates instead of showing old totals', () => {
    const {app,http,fixture} = dailyNavigation();
    http.expectOne('/api/market-analysis/daily?date=2026-11-30').flush({tradingDate:'2026-11-30'});
    app.selectDailyAnalysisDate('2026-11-28');
    expect(app.dailyAnalysis).toBeNull();
    expect(app.dailyAnalysisError).toContain('No available recorded session');
    expect(app.adjacentDailyAnalysisDate(-1)).toBe('2026-11-27');
    expect(app.adjacentDailyAnalysisDate(1)).toBe('2026-11-30');
    for (const date of ['', '2026-12-01', '2020-01-01']) {
      app.selectDailyAnalysisDate(date);
      expect(app.dailyAnalysisError).toContain('valid date');
    }
    fixture.destroy(); http.verify();
  });

  it('keeps date selection usable when the catalog fails and reports availability errors', () => {
    const fixture = TestBed.createComponent(App);
    const app = fixture.componentInstance as unknown as DailyNavigation;
    const http = TestBed.inject(HttpTestingController);
    app.openDailyAnalysis();
    http.expectOne('/api/market-analysis/daily/sessions').flush({}, {status:503,statusText:'Unavailable'});
    expect(app.dailyAnalysisSessionsError).toContain('Choose a date');
    http.expectOne(r=>r.url==='/api/market-analysis/daily').flush({message:'Available from 15:15 IST'}, {status:409,statusText:'Conflict'});
    expect(app.dailyAnalysisError).toBe('Available from 15:15 IST');
    expect(app.dailyAnalysisLoading).toBe(false);
    fixture.destroy(); http.verify();
  });

  it('rejects a response for a different session and cancels the catalog on close', () => {
    const {app,http,fixture} = dailyNavigation();
    http.expectOne('/api/market-analysis/daily?date=2026-11-30').flush({tradingDate:'2026-11-27'});
    expect(app.dailyAnalysis).toBeNull();
    expect(app.dailyAnalysisError).toContain('different date');
    app.openDailyAnalysis();
    const catalog = http.expectOne('/api/market-analysis/daily/sessions');
    app.closeDailyAnalysis();
    expect(catalog.cancelled).toBe(true);
    fixture.destroy(); http.verify();
  });

  it('index totals include closed Hero Zero but not open-position running or partial P&L', () => {
    const fixture = TestBed.createComponent(App);
    const app = fixture.componentInstance as unknown as DailyNavigation;
    const report = {trades:[
      {market:'SENSEX',closedAtUtc:'2026-11-30T10:00:00Z',netRealisedPnl:100},
      {market:'sensex',closedAtUtc:'2026-11-30T10:00:00Z',netRealisedPnl:-20},
      {market:'NIFTY',strategy:'HeroZero',closedAtUtc:'2026-11-30T10:00:00Z',netRealisedPnl:50},
      {market:'NIFTY',closedAtUtc:null,netRealisedPnl:200},
    ]} as DailyDiagnostics;
    expect(app.dailyMarketNet(report,'sensex')).toBe(80);
    expect(app.dailyMarketNet(report,'nifty')).toBe(50);
    fixture.destroy();
  });

  it('renders paper mode and requires sign-in for the live workspace', async () => {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/system/status').flush({
      mode: 'Paper',
      liveTradingAvailable: false,
      tradingEnabled: false,
      status: 'FoundationOnly',
      observedAtUtc: '2026-07-30T04:00:00Z',
    });
    http.expectOne('/api/auth/me').flush(null, { status: 401, statusText: 'Unauthorized' });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('Paper');
    expect(fixture.nativeElement.textContent).toContain('Administrator sign in');
    expect(fixture.nativeElement.textContent).toContain('Live market visibility');
    expect(fixture.nativeElement.textContent).not.toContain('Operating mode');
    expect(fixture.nativeElement.textContent).not.toContain('Nifty command view');
    http.verify();
  });

  it('repaints immediately after authentication and always exposes token entry', async () => {
    const currentUser = new Subject<CurrentUser | null>();
    TestBed.overrideProvider(AuthService, {
      useValue: { currentUser: () => currentUser.asObservable() },
    });
    TestBed.overrideProvider(GrowwTokenService, {
      useValue: { getStatus: () => NEVER },
    });
    TestBed.overrideProvider(TradingWorkspaceService, {
      useValue: {
        getMarket: () => NEVER,
        updates$: () => NEVER,
        valuations$:()=>NEVER, indexQuotes$:()=>NEVER, getValuation:()=>NEVER,
        connect: () => Promise.resolve(),
        disconnect: () => Promise.resolve(),
      },
    });
    TestBed.overrideProvider(PaperRiskService, {
      useValue: {
        getKillSwitch: () => NEVER, setKillSwitch: () => NEVER,
        getDailyLossOverride: () => NEVER, setDailyLossOverride: () => NEVER,
      },
    });

    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/system/status').flush({
      mode: 'Paper',
      liveTradingAvailable: false,
      tradingEnabled: false,
      status: 'FoundationOnly',
      observedAtUtc: '2026-08-03T03:00:00Z',
    });

    currentUser.next({ username: 'administrator', roles: ['Administrator'] });
    await fixture.whenStable();

    expect(fixture.nativeElement.querySelector('.market-tab--active')?.textContent).toContain('Nifty');
    expect(fixture.nativeElement.textContent).toContain('Sensex');
    expect(fixture.nativeElement.querySelector('.workspace-heading')).toBeNull();
    expect(fixture.nativeElement.textContent).toContain('Checking token status');
    expect(fixture.nativeElement.textContent).not.toContain('Enable loud trade alerts');
    expect(fixture.nativeElement.textContent).not.toContain('Trade alerts on');
    expect(fixture.nativeElement.querySelector('.desk-reports button')?.textContent).toContain('Reports');
    expect(fixture.nativeElement.querySelectorAll('app-research-capture-health')).toHaveLength(0);
    expect(fixture.nativeElement.querySelector('.terminal-health')).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain('Add today’s token');
    http.verify();
  });

  it('keeps the desk focused on chart and trades and exposes diagnostics on demand', async () => {
    const requests: string[] = [];
    TestBed.overrideProvider(AuthService, {
      useValue: { currentUser: () => of({ username: 'administrator', roles: ['Administrator'] }) },
    });
    TestBed.overrideProvider(GrowwTokenService, { useValue: { getStatus: () => NEVER } });
    TestBed.overrideProvider(PaperRiskService, {
      useValue: {
        getKillSwitch: () => NEVER, setKillSwitch: () => NEVER,
        getDailyLossOverride: () => NEVER, setDailyLossOverride: () => NEVER,
      },
    });
    TestBed.overrideProvider(TradingWorkspaceService, {
      useValue: {
        getMarket: (market: string) => {
          requests.push(market);
          return of({
          instrument: market.toUpperCase(), exchange: market === 'sensex' ? 'BSE' : 'NSE', timeframe: '1m', mode: 'Paper',
          feedStatus: 'Live', isLive: true, isFresh: true,
          lastMarketTimestampUtc: '2026-08-03T08:30:00Z', observedAtUtc: new Date().toISOString(),
          completedTradePnl:{tradingDate:sessionKey(new Date().toISOString()),netPnl:0,tradeCount:0},
          statusMessage: null, candles: [], overlays: [], evaluations: [{
            evaluationId: 'evaluation-1', candleTimeUtc: '2026-08-03T08:30:00Z',
            strategy: 'opening-range-breakout 1.0.0', outcome: 'NoSignal', currentPrice: 24600,
            openingRangeHigh: 24620, openingRangeLow: 24550, vwap: 24590,
            fastEma: 24601, slowEma: 24595, atrPercent: 0.3, relativeFuturesVolume: 0.62,
            regime: 'WeakBullishTrend', regimeBias: 'Buy', regimeConfidence: 0.49,
            failedConditions: ['Relative futures volume 0.62 is below 0.75.'], signalId: null,
            optionSymbol: null, optionType: null, optionExpiry: null, optionStrike: null,
            optionPremium: null, realisedPnl: null,
          }],
          paperAutomation: {
            status: 'WarmingUp', tradingPermitted: false, message: 'Waiting for confirmation.',
            observedAtUtc: new Date().toISOString(), tradesToday: 0, realisedPnl: 0,
            unrealisedPnl: 0, activeSignalId: null, activeDirection: null,
            activeQuantity: null, entryPrice: null, stopLoss: null, target: null,
            selectedOptionSymbol: null, selectedOptionType: null, selectedOptionExpiry: null,
            selectedOptionStrike: null, selectedOptionLotSize: null,
            currentOptionPrice: null,
            portfolioRisk: {
              openPositions: 0, capitalExposure: 0, openRiskAtStops: 0,
              dailyLossConsumed: 0, maximumDailyLoss: 5000,
              quoteUnavailablePositions: 0, reconciliationHealthy: true,
              observedAtUtc: '2026-08-03T08:30:00Z',
            },
            readinessChecks: [
              { code: 'history', label: 'Previous-session context', ready: true,
                detail: 'Previous close available' },
              { code: 'future', label: 'Nifty futures confirmation', ready: false,
                detail: '18/21 candles' },
            ],
          },
        }); },
        updates$: () => NEVER,
        valuations$:()=>NEVER, indexQuotes$:()=>NEVER, getValuation:()=>NEVER,
        connect: () => Promise.resolve(),
        disconnect: () => Promise.resolve(),
      },
    });

    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/system/status').flush({
      mode: 'Paper', liveTradingAvailable: false, tradingEnabled: false,
      status: 'FoundationOnly', observedAtUtc: '2026-08-03T08:30:00Z',
    });
    await fixture.whenStable();
    fixture.detectChanges();

    const desk: HTMLElement = fixture.nativeElement;
    expect(desk.querySelector('.chart-panel--compact .desk-chart-title')?.textContent).toContain('Nifty');
    // The quote header must not inherit the generic dialog heading's stacked first child.
    expect(desk.querySelector('.desk-quote-header')?.classList.contains('panel-heading')).toBe(false);
    expect(desk.querySelector('.positions-heading')?.textContent).toContain('Positions & outcomes');
    expect(Array.from(desk.querySelectorAll('.market-tab-group .market-name')).map(item => item.textContent?.trim()))
      .toEqual(['Nifty', 'Sensex', 'Swing Scanner', 'Groww positions', 'Daily Analysis']);
    expect(desk.querySelector('.terminal-mode')?.textContent).toContain('Live unavailable');
    expect(desk.querySelector('.chart-panel--compact .chart-status-rail')).toBeNull();
    expect(desk.querySelector('.desk-chart-toolbar .legend')).toBeNull();
    expect(desk.querySelector('select[aria-label="Chart timeframe"]')).toBeNull();
    expect(desk.querySelector('.desk-session-summary')?.textContent).toContain('Session P&L');
    expect(desk.querySelector('.desk-session-summary')?.textContent).toContain('Updated');
    expect(desk.querySelector('.desk-previous-close')?.textContent).toContain('Prev close');
    expect(desk.querySelector('.desk-quote-header app-futures-pressure')).toBeNull();
    expect(desk.querySelector('.workspace-priority-chart')?.nextElementSibling?.classList.contains('terminal-positions')).toBe(true);
    expect(desk.querySelector('.desk-chart-toolbar .desk-paper-stop')).toBeNull();
    expect(desk.querySelectorAll('.terminal-position-market')).toHaveLength(2);
    expect(desk.querySelector('.workspace-priority-events')?.classList.contains('terminal-history-open')).toBe(false);
    expect(desk.textContent).not.toContain('SESSION READINESS');
    expect(desk.textContent).not.toContain('Relative futures volume 0.62 is below 0.75.');
    expect([...requests].sort()).toEqual(['nifty', 'sensex']);
    for (const [label, instrument] of [['Sensex','SENSEX'], ['Nifty','NIFTY']]) {
      const tab = Array.from(desk.querySelectorAll('.market-tab-group button')).find(button => button.querySelector('.market-name')?.textContent?.trim() === label) as HTMLButtonElement;
      tab!.click();
      expect(fixture.componentInstance['workspace']?.instrument).toBe(instrument);
      fixture.detectChanges();
    }
    expect(requests).toHaveLength(2); // No network round trip during both switches.
    const prices = [25570.85, 82126.4] as const;
    (['nifty', 'sensex'] as const).forEach((market, index) => {
      const current = fixture.componentInstance['marketViews'].get(market)!;
      const observedAt = new Date().toISOString();
      fixture.componentInstance['acceptView'](market, {...current, observedAtUtc:observedAt,
        chartDisplay:{source:'Upstox',isFresh:true,quoteIsFresh:true,candlesAreFresh:true,
          timestampUtc:observedAt,evaluatedAtUtc:observedAt,lastPrice:prices[index]}}, false);
    });
    fixture.detectChanges();
    expect(Array.from(desk.querySelectorAll('.terminal-market-price')).map(item => item.textContent?.trim()))
      .toEqual(['(25,570.85)', '(82,126.40)']);
    expect(Array.from(desk.querySelectorAll<HTMLElement>('.terminal-market-price')).every(item => item.title === 'Live index price')).toBe(true);
    const navigationButtons = Array.from(desk.querySelectorAll<HTMLButtonElement>('.market-tab-group > button'));
    expect(navigationButtons.map(button => button.querySelector('.market-name')?.textContent?.trim()))
      .toEqual(['Nifty', 'Sensex', 'Swing Scanner', 'Groww positions', 'Daily Analysis']);
    expect(desk.querySelector('#workspace-menu')?.textContent).not.toContain('Swing Scanner');
    navigationButtons[2].click();
    expect(fixture.componentInstance['swingScannerOpen']).toBe(true);
    expect(fixture.componentInstance['terminalMenuOpen']).toBe(false);
    expect(fixture.componentInstance['selectedMarket']).toBe('nifty');
    fixture.componentInstance['swingScannerOpen'] = false;
    navigationButtons[3].click();
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/broker/groww/positions').flush({
      positions:[],observedAtUtc:new Date().toISOString(),capability:'ReadOnly'});
    fixture.detectChanges();
    expect(desk.querySelector('[aria-label="Groww live positions"]')?.textContent).toContain('Groww positions');
    fixture.componentInstance['closeGrowwPositions']();
    navigationButtons[4].click();
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/market-analysis/daily/sessions').flush({
      dates:['2026-11-30'],earliestDate:'2026-11-30',latestDate:'2026-11-30'});
    const dailyRequest = http.expectOne(request => request.url === '/api/market-analysis/daily' &&
      request.params.get('date') === '2026-11-30');
    fixture.detectChanges();
    expect(desk.querySelector('[aria-label="Daily trading analysis"]')?.textContent).toContain('Daily Analysis');
    fixture.componentInstance['closeDailyAnalysis']();
    expect(dailyRequest.cancelled).toBe(true);
    (desk.querySelector('.desk-reports > button') as HTMLButtonElement).click();
    fixture.detectChanges();
    const logsButton = Array.from(desk.querySelectorAll('#desk-report-links button'))
      .find(button => button.textContent?.includes('Research logs')) as HTMLButtonElement;
    logsButton.click();
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Relative futures volume 0.62 is below 0.75.');
    const sensex = fixture.componentInstance['marketViews'].get('sensex')!;
    const active = {signalId:'sensex-active',fillPrice:100,exitTimeUtc:null,lifecycleStatus:'Active'};
    fixture.componentInstance['acceptView']('sensex', {...sensex,
      observedAtUtc:new Date().toISOString(),
      paperAutomation:{...sensex.paperAutomation,realisedPnl:1200,unrealisedPnl:300},
      overlays:[active as TradingWorkspaceSnapshot['overlays'][number]]}, false);
    fixture.detectChanges();
    expect(desk.querySelector('.market-tab--positions')?.textContent).toContain('Sensex');
    expect(desk.querySelector('.market-position-count')?.textContent).toContain('1 active');
    expect(desk.querySelector('.terminal-total')?.textContent).toContain('Closed net · Both₹0.00');
    expect(desk.querySelector('.terminal-position-market.has-positions')?.textContent).toContain('Sensex');
    expect(desk.querySelector('.terminal-position-market.has-positions')?.textContent).toContain('1 open');
    expect(fixture.componentInstance['selectedMarket']).toBe('nifty');
    fixture.componentInstance['acceptView']('sensex', {...sensex,observedAtUtc:new Date().toISOString(),
      completedTradePnl:{tradingDate:sessionKey(new Date().toISOString()),netPnl:1200,tradeCount:1}}, false);
    fixture.detectChanges();
    expect(desk.querySelector('.market-tab--positions')).toBeNull();
    expect(desk.querySelector('.terminal-total')?.textContent).toContain('1,200.00');
    expect(desk.querySelectorAll('.terminal-market-pnl')[1]?.textContent).toContain('1,200');
    const panel=desk.querySelector('.terminal-strategy-toggle') as HTMLButtonElement;
    panel.click();fixture.detectChanges();
    expect(fixture.componentInstance['chartPanelOpen']).toBe(false);
    expect(fixture.componentInstance['chartToolsOpen']).toBe(false);
    panel.click();fixture.detectChanges();
    expect(fixture.componentInstance['chartPanelOpen']).toBe(true);
    (desk.querySelector('[aria-label="Chart indicators and decision details"]') as HTMLButtonElement).click();fixture.detectChanges();
    expect(fixture.componentInstance['chartToolsOpen']).toBe(true);
    (desk.querySelector('.terminal-menu-toggle') as HTMLButtonElement).click();fixture.detectChanges();
    expect(desk.querySelector('#workspace-menu')?.classList.contains('terminal-menu-open')).toBe(true);
    (desk.querySelector('.terminal-history-toggle') as HTMLButtonElement).click();fixture.detectChanges();
    expect(desk.querySelector('.workspace-priority-events')?.classList.contains('terminal-history-open')).toBe(true);
    const nifty = fixture.componentInstance['marketViews'].get('nifty')!;
    fixture.componentInstance['acceptView']('nifty', {...nifty,
      observedAtUtc: new Date().toISOString(),
      overlays: [{...active, signalId: 'failed-nifty', status: 'Filled', quantity: 650,
        fillPrice: 208.15, lifecycleStatus: 'Failed setup exit', executionInstrument: 'NIFTY26NOV25300PE',
        entryTimeUtc: '2026-11-18T05:07:04Z', exitTimeUtc: '2026-11-18T05:11:09Z',
        realisedPnl: -7179.87, grossRealisedPnl: -6825, realisedCosts: 354.87,
        maximumAdverseLoss: 6825, maximumFavourablePnl: 2730,
      } as TradingWorkspaceSnapshot['overlays'][number]]}, false);
    fixture.detectChanges();
    const ledger = desk.querySelector('.workspace-priority-events')!.textContent!;
    expect(ledger).toContain('Setup exit');
    expect(ledger).toContain('Net P&L');
    expect(ledger).toContain('−7,179.87');
    expect(ledger).toContain('Gross');
    expect(ledger).toContain('355');
    expect(ledger).toContain('MAE');
  });

  it.each(['nifty','sensex'])('keeps %s streaming while HTTP is pending and rejects a late response',market=>{
    const stream=new Subject<WorkspaceValuationSnapshot>();
    const poll=new Subject<WorkspaceValuationSnapshot>();
    const getValuation=vi.fn((code:string)=>code===market?poll:NEVER);
    TestBed.overrideProvider(AuthService,{useValue:{currentUser:()=>of({username:'administrator',roles:['Administrator']})}});
    TestBed.overrideProvider(GrowwTokenService,{useValue:{getStatus:()=>NEVER}});
    TestBed.overrideProvider(TradingWorkspaceService,{useValue:{
      getMarket:()=>NEVER,updates$:()=>NEVER,valuations$:()=>stream,indexQuotes$:()=>NEVER,getValuation,
      connect:()=>Promise.resolve(),disconnect:()=>Promise.resolve()}});
    const fixture=TestBed.createComponent(App);
    fixture.detectChanges();
    const app=fixture.componentInstance,now=Date.now();
    const at=new Date(now).toISOString(), earlier=new Date(now-1000).toISOString();
    expect(getValuation.mock.calls.map(c=>c[0]).sort()).toEqual(['nifty','sensex']);
    app['marketViews'].set(market as 'nifty'|'sensex',{marketCode:market, observedAtUtc:earlier,
      overlays:[{signalId:'t',entryTimeUtc:earlier,positionAtUtc:earlier,quantity:1,fillPrice:100}]} as unknown as TradingWorkspaceSnapshot);
    const value=(price:number,readAtUtc:string,observedAtUtc:string):WorkspaceValuationSnapshot=>({
      market,readAtUtc,observedAtUtc,positions:[{tradeId:'t',positionAtUtc:earlier,closedAtUtc:null,price,
        quantity:1,entryPrice:100,pnl:null,quote:{status:'Fresh',provider:'Groww',sourceAtUtc:observedAtUtc,
          receivedAtUtc:observedAtUtc,evaluatedAtUtc:observedAtUtc}}]});
    const price=()=>app['marketViews'].get(market as 'nifty'|'sensex')?.overlays[0].currentOptionPrice;
    stream.next(value(110,at,at));
    expect(price()).toBe(110);
    poll.next(value(98,earlier,earlier));
    poll.complete();
    expect(price()).toBe(110);
    expect(app['valuationRequests'].has(market)).toBe(false);
    expect(app['valuationRequests'].has(market==='nifty'?'sensex':'nifty')).toBe(true);
    fixture.destroy();
  });

  it('opens the Sensex workspace while Natural Gas is hidden', async () => {
    TestBed.overrideProvider(AuthService, {
      useValue: { currentUser: () => of({ username: 'administrator', roles: ['Administrator'] }) },
    });
    TestBed.overrideProvider(GrowwTokenService, { useValue: { getStatus: () => NEVER } });
    TestBed.overrideProvider(TradingWorkspaceService, {
      useValue: { getMarket: () => NEVER, updates$: () => NEVER, valuations$:()=>NEVER, indexQuotes$:()=>NEVER, getValuation:()=>NEVER,
        connect: () => Promise.resolve(), disconnect: () => Promise.resolve() },
    });
    TestBed.overrideProvider(PaperRiskService, { useValue: {
      getKillSwitch: () => NEVER, setKillSwitch: () => NEVER,
      getDailyLossOverride: () => NEVER, setDailyLossOverride: () => NEVER,
    }});
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/system/status').flush({
      mode: 'Paper', liveTradingAvailable: false, tradingEnabled: false,
      status: 'FoundationOnly', observedAtUtc: '2026-08-20T08:30:00Z',
    });
    await fixture.whenStable(); fixture.detectChanges();

    const sensexButton = Array.from(fixture.nativeElement.querySelectorAll('button'))
      .find((button: unknown) => (button as HTMLButtonElement).textContent?.includes('Sensex')) as HTMLButtonElement;
    sensexButton.click(); fixture.detectChanges();

    expect(window.location.pathname).toBe('/sensex');
    expect(fixture.nativeElement.querySelector('.market-tab--active')?.textContent).toContain('Sensex');
    expect(fixture.nativeElement.querySelector('.workspace-heading')).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain('Feed integration pending');

    expect(fixture.nativeElement.querySelector('.market-tabs')?.textContent).not.toContain('Natural Gas');
    expect(fixture.nativeElement.textContent).not.toContain('Natural Gas Mini Futures command view');
  });
});
