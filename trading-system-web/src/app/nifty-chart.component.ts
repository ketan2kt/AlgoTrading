import { chartPalette } from './chart-palette';
import { indexQuoteFresh } from './workspace-valuation';
import { indexChange } from './index-change';
import {
  AfterViewInit,
  Component,
  ElementRef,
  Input,
  OnChanges,
  OnDestroy,
  SimpleChanges,
  output,
  signal,
  ViewChild,
} from '@angular/core';
import {
  CandlestickData,
  CandlestickSeries,
  ColorType,
  createChart,
  createSeriesMarkers,
  HistogramData,
  HistogramSeries,
  IChartApi,
  IPriceLine,
  ISeriesApi,
  ISeriesMarkersPluginApi,
  LineData,
  LineSeries,
  LineStyle,
  LineType,
  SeriesMarker,
  WhitespaceData,
  Time,
} from 'lightweight-charts';
import { TradingWorkspaceSnapshot, WorkspaceTradeOverlay } from './trading-workspace';
import {
  aggregateCandles,
  aggregateVolumeBars,
  currentSessionLogicalRange,
  latestIstSessionDate,
} from './chart-candles';
import { formatChartTimeIst, formatCrosshairTimeIst } from './chart-time';
import { chartPriceLineTitles } from './chart-labels';
import { chartLevels, ema, sessionVwap } from './chart-overlays';
import { chartTradeFills } from './chart-entry-fills';
import { ChartTradeMarkers } from './chart-trade-markers';
import {chartTrendIndicators, closedIndicatorCandles, TrendPoint} from './chart-trend-indicators';
import {chartDirection, confirmedZones, directionHistory, zoneColor, type PriceZone} from './chart-direction';
import {FormingMinute,formingDirection,formingZones,type FormingQuote} from './chart-forming';
import type {WorkspaceCandle} from './trading-workspace';
import {ChartDirectionLayer} from './chart-direction-layer';
import {chartIndicatorDefaults, savedChartIndicators, terminalIndicatorKey, ChartOverlayVisibility} from './chart-indicator-preferences';
import {MarketReadComponent, marketFields, marketOptions} from './market-read.component';
import type {MarketRead} from './market-read';
import {StrategyPanelComponent} from './strategy-panel.component';
import {strategyOptions, type StrategyDesk} from './strategy-panel';

@Component({
  selector: 'app-nifty-chart',
  standalone: true,
  imports:[MarketReadComponent, StrategyPanelComponent],
  template: `
    <div class="chart-shell" [class.terminal-chart]="terminal" [class.tools-open]="controlsOpen" [class.has-read]="showRead"
         [class.strategy-open]="showStrategies" [class.panel-closed]="!panelOpen">
      @if (terminal) {
        <div class="market-row">
          <ng-content />
          @if (direction(); as read) {
            @if (visibility.direction || visibility.phase || visibility.strength) {
              <div class="direction-row" [attr.title]="read.asOf ? (read.live ? 'Provisional at ' : 'Closed candles through ') + clock.format(read.asOf*1000) + ' IST' : 'Waiting for candles'">
                <span class="reading-state" [class.rising]="read.live">{{read.live ? 'Live' : 'Closed'}}</span>
                @if (visibility.direction) {
                  <span class="frames">
                    @for (frame of read.frames; track frame.width) {
                      <span [attr.title]="frame.width + 'm · ' + (frame.current?.bias ?? 'Waiting for three complete candles')">{{frame.width}}m <b [style.color]="frame.color">{{frame.arrow}}</b></span>
                    }
                  </span>
                }
                @if (visibility.phase) {
                  <b class="phase" [class.rising]="read.phase.startsWith('Bullish')" [class.falling]="read.phase.startsWith('Bearish')">{{read.summary}}</b>
                }
                @if (visibility.strength) {
                  <span class="strength" title="Selected interval: net move over three candles relative to their ranges. Strengthening means that direction is getting stronger, not that price is rising. Not a probability.">
                    <span>{{timeframeMinutes}}m strength</span>
                    <b [class.rising]="read.side==='Up'" [class.falling]="read.side==='Down'">{{read.strength == null ? '—' : read.side + ' ' + read.strength + '/100'}}</b>
                    @if (read.movement) { <span class="movement">· {{read.movement}}</span> }
                  </span>
                }
              </div>
            }
          }
        </div>
      }
      <div class="chart-tools">
      <details class="engine-read">
        <summary>
          <b>Decision</b>
        @if (snapshot?.engineRead; as d) {
          <span>{{timeIst(d.candleTimeUtc)}} IST · {{humanize(d.outcome)}}</span>
          <span class="decision-preview">{{d.reason || 'View details'}}</span>
        } @else { <span class="decision-preview">No recorded entry decision for this session yet.</span> }
          <span class="decision-expand" aria-hidden="true">⌄</span>
        </summary>
        <div class="decision-details">
          @if (snapshot?.engineRead; as d) {
            <span>{{d.reason || 'No additional reason recorded.'}}</span>
            @if (d.indexConfirmationLevel != null) { <span>Index confirmation {{d.indexConfirmationLevel.toFixed(2)}}</span> }
          } @else { <span>Waiting for the first recorded entry decision.</span> }
        </div>
      </details>
        <div class="overlay-controls" aria-label="Chart overlays">
          <button type="button" [class.active]="visibility.day" [attr.aria-pressed]="visibility.day" (click)="toggle('day')">Day H/L</button>
          <button type="button" [class.active]="visibility.previous" [attr.aria-pressed]="visibility.previous" (click)="toggle('previous')">Prev H/L/C</button>
          <button type="button" [class.active]="visibility.openingRange" [attr.aria-pressed]="visibility.openingRange" (click)="toggle('openingRange')">Opening range</button>
          <button type="button" [class.active]="visibility.vwap && !snapshot?.chartDisplay" [attr.aria-pressed]="visibility.vwap && !snapshot?.chartDisplay" [disabled]="!!snapshot?.chartDisplay" (click)="toggle('vwap')">VWAP</button>
          <button type="button" [class.active]="visibility.ema" [attr.aria-pressed]="visibility.ema" (click)="toggle('ema')">EMA 9/21</button>
          <button type="button" [class.active]="visibility.structure" [attr.aria-pressed]="visibility.structure" (click)="toggle('structure')" title="Latest confirmed swing high/low, shown as current reference levels. Two-left/two-right closed-bar confirmation. Display only.">Swing levels</button>
          <button type="button" [class.active]="visibility.adx" [attr.aria-pressed]="visibility.adx" (click)="toggle('adx')" title="Wilder ADX/DMI 14: strength (purple), +DI (green), −DI (red). Completed candles only.">ADX/DMI</button>
          <button type="button" [class.active]="visibility.chandelier" [attr.aria-pressed]="visibility.chandelier" (click)="toggle('chandelier')" title="Chandelier 22 periods, 3× Wilder ATR: uptrend and downtrend reference lines. Not your actual stop.">Chandelier</button>
          @if (terminal) {
            @for (option of directionOptions; track option.key) {
              <button type="button" [class.active]="visibility[option.key]" [attr.aria-pressed]="visibility[option.key]"
                [title]="option.tip" (click)="toggle(option.key)">{{option.label}}</button>
            }
            <button type="button" [class.active]="visibility.structureHistory" [attr.aria-pressed]="visibility.structureHistory" (click)="toggle('structureHistory')" title="Show historical swing lines, dots and HH/HL/LH/LL/break annotations. CE/PE trade markers are always retained.">Structure history</button>
            <span>Market read · display only</span>
            @for (option of marketOptions;track option.key) {
              <button type="button" [class.active]="visibility[option.key]" [attr.aria-pressed]="visibility[option.key]"
                [title]="option.tip" (click)="toggle(option.key)">{{option.label}}</button>
            }
            <span>Strategies · display only</span>
            @for (option of strategyOptions;track option.key) {
              <button type="button" [class.active]="visibility[option.key]" [attr.aria-pressed]="visibility[option.key]"
                [title]="option.tip" (click)="toggle(option.key)">{{option.label}}</button>
            }
            <button type="button" (click)="resetIndicators()">Clean defaults</button>
          }
          @if(trendText){<span title="Display-only · completed candles · trading rules unchanged">{{trendText}}</span>}
          @if (rangeText) { <span>{{rangeText}}</span> }
        </div>
      </div>
      <div class="chart-stage">
        <div class="plot-area">
        <div #chart class="chart" [attr.aria-label]="'Live ' + snapshot?.instrument + ' candlestick chart'"></div>
        <div class="volume-label" [style.bottom.px]="(visibility.adx ? 115 : 25) + (visibility.trendStrip ? 6 : 0)">FUTURES VOLUME</div>
        @if (!snapshot?.candles?.length) {
          <div class="chart-empty">
            <strong>Waiting for live {{ snapshot?.instrument || 'market' }} candles</strong>
            <span>{{ snapshot?.statusMessage || 'The chart starts only after verified live data arrives.' }}</span>
          </div>
        }
        </div>
        @if (terminal && panelOpen) {
          <aside class="indicator-legend" aria-label="Indicator values, separate from price scale">
            @if (desk) {
              <div class="panel-switch">
                <button type="button" [attr.aria-pressed]="showStrategies" (click)="strategyTab=true">Strategies</button>
                <button type="button" [attr.aria-pressed]="!showStrategies" (click)="strategyTab=false">Levels</button>
                <button type="button" aria-label="Collapse side panel" (click)="collapse.emit()">›</button>
              </div>
            }
            @if (showStrategies && desk && snapshot) {
              <app-strategy-panel [desk]="desk" [snapshot]="snapshot" [now]="displayNow" [options]="visibility"/>
            } @else {
            @if (showRead) {
              <app-market-read [data]="marketRead" [options]="visibility" />
            }
            <div class="level-list">
            <strong>INDICATOR LEVELS</strong>
            @for (label of legendLevels(); track label.title) {
              <div class="indicator-legend-row" [title]="label.title" [style.border-left-color]="label.color">
                <span>{{axisCaption(label.title)}}</span><b>{{label.price.toFixed(2)}}</b>
              </div>
            }
            @if (!legendLevels().length) { <small>No enabled levels available.</small> }
            @if (visibility.trendStrip) {
              <div class="trend-key">
                <strong>TREND HISTORY</strong>
                <span class="rising">Bullish</span><span>Sideways</span><span class="falling">Bearish</span>
              </div>
            }
            </div>
            }
          </aside>
        }
      </div>
      @if (fills().length) {
        <details class="fill-key">
          <summary>Trade markers ({{fills().length}}) · CE/PE entry · CE/PE EXIT final exit · select a candle for details</summary>
          @for (fill of fills(); track fill.tradeId + fill.kind) { <p>{{fillDetail(fill)}}</p> }
        </details>
        @if (selectedFills.length) { <div class="fill-readout">@for (fill of selectedFills; track fill.tradeId + fill.kind) { <p>{{fillDetail(fill)}}</p> }</div> }
      }
    </div>
  `,
  styles: [
    `
      :host,
      .chart-shell {
        display: block;
        min-width: 0;
      }
      .chart-shell { display:grid; grid-template-columns:minmax(0,1fr); align-items:start; background:var(--ui-surface); }
      .chart-stage { position:relative; min-width:0; min-height:clamp(280px,50dvh,440px); }
      .chart {
        width: 100%;
        height: clamp(280px, 50dvh, 440px);
      }
      .chart-empty {
        position: absolute;
        inset: 0;
        display: grid;
        place-content: center;
        gap: 0.5rem;
        text-align: center;
        color: var(--ui-muted);
        pointer-events: none;
      }
      .chart-empty strong {
        color: var(--ui-ink);
        font-size: 1.05rem;
      }
      .volume-label {
        position: absolute;
        left: 10px;
        bottom: 25px;
        color: var(--ui-muted);
        font-size: 0.62rem;
        letter-spacing: 0.08em;
        pointer-events: none;
      }
      .overlay-controls { display:flex; align-items:center; gap:5px; padding:6px 10px; overflow-x:auto; border-bottom:1px solid var(--ui-edge); background:var(--ui-surface); }
      .overlay-controls button { flex-shrink:0; min-height:28px; padding:4px 8px; border:1px solid var(--ui-edge); border-radius:5px; background:var(--ui-surface); color:#42604a; font:inherit; font-size:.68rem; cursor:pointer; white-space:nowrap; }
      .overlay-controls button.active { border-color:#6d987b; color:#205b39; background:var(--ui-raised); }
      .overlay-controls button:hover { background:var(--ui-raised); }
      .overlay-controls button:focus-visible,.engine-read summary:focus-visible { outline:2px solid #176c3c; outline-offset:2px; }
      .overlay-controls span { margin-left:auto; padding-left:8px; color:var(--ui-muted); font-size:.68rem; white-space:nowrap; }
      .engine-read,.fill-key,.fill-readout { margin:0; padding:4px 9px; border-bottom:1px solid var(--ui-edge); background:var(--ui-surface); color:#254c37; font-size:.75rem; }
      .engine-read { padding:0; min-width:0; }
      .engine-read summary { display:flex; align-items:center; gap:8px; min-height:24px; padding:2px 9px; box-sizing:border-box; list-style:none; cursor:pointer; font-size:.72rem; }
      .engine-read summary::-webkit-details-marker { display:none; }
      .engine-read summary > b,.engine-read summary > span:not(.decision-preview) { flex-shrink:0; }
      .decision-preview { overflow:hidden; white-space:nowrap; text-overflow:ellipsis; min-width:0; }
      .decision-expand { margin-left:auto; }
      .engine-read[open] .decision-expand { transform:rotate(180deg); }
      .decision-details { display:grid; gap:3px; padding:5px 9px; border-top:1px solid var(--ui-edge); overflow-wrap:anywhere; }
      @media(max-width:560px) { .engine-read summary { min-height:30px; } .decision-preview { display:none; } }
      .fill-key summary { cursor:pointer; } .fill-key p { margin:3px 0; }
      :host:has(.terminal-chart) { height:100%; min-height:0; }
      .market-row { display:flex; flex-wrap:wrap; align-items:center; justify-content:space-between; gap:3px 10px; padding:5px 10px; background:var(--ui-chart); border-bottom:1px solid var(--ui-edge); }
      .direction-row,.frames,.strength { display:flex; align-items:center; gap:6px; }
      .direction-row { font:12px/1.3 system-ui,sans-serif; font-variant-numeric:tabular-nums; flex-wrap:wrap; gap:3px 0; }
      .direction-row > * { white-space:nowrap; }
      .reading-state { font-size:10px; font-weight:600; }
      .direction-row > * + * { margin-left:12px; padding-left:12px; border-left:1px solid var(--ui-edge); }
      .frames { gap:12px; }.frames b { font-size:16px; line-height:1; }
      .rising { color:#075d38; }.falling { color:#a5283b; }
      .movement { color:#735010; font-weight:600; }
      .trend-key { display:grid; gap:6px; margin-top:16px; }
      .trend-key strong { font-size:10px; }
      .trend-key span::before { content:''; display:inline-block; vertical-align:middle; width:18px; height:5px; margin-right:7px; background:#798985; }
      .trend-key .rising::before { background:#08794b; }.trend-key .falling::before { background:#ba3547; }
      @media(max-width:1000px) {
        .direction-row { font-size:11px; }.frames { gap:6px; }
        .direction-row > * + * { margin-left:7px; padding-left:7px; }
        .market-row { padding:4px 7px; }
      }
      @media(max-width:500px) {
        .direction-row > .strength { flex-basis:100%; margin:0; padding:0; border:0; }
      }
      .terminal-chart { height:100%; min-height:0; display:flex; flex-direction:column; align-items:stretch; position:relative; background:var(--ui-surface); }
      .terminal-chart .chart-stage { flex:1; min-height:0; width:100%; display:flex; }
      .plot-area {flex:1;min-width:0;min-height:0;position:relative}
      .terminal-chart .chart { position:absolute; inset:0; width:100%; height:100%; }
      .terminal-chart {--rail:148px}
      .terminal-chart.has-read {--rail:202px}
      .terminal-chart.strategy-open {--rail:clamp(224px,19vw,249px)}
      .terminal-chart.panel-closed {--rail:0px}
      .panel-switch {display:flex;gap:2px;position:sticky;top:-9px;background:var(--ui-surface);z-index:1;margin-bottom:5px;border-bottom:1px solid var(--ui-edge)}
      .panel-switch button {flex:1;cursor:pointer;background:transparent;color:var(--ui-muted);padding:5px 2px;border:none;font:600 11px system-ui}
      .panel-switch button:last-child {flex:0 0 23px;font-size:16px;line-height:14px}
      .panel-switch button[aria-pressed=true] {color:var(--ui-ink);box-shadow:inset 0 -2px #177148}
      .terminal-chart .chart-tools { display:none; position:absolute; z-index:8; right:8px; top:8px; width:min(500px,calc(100% - 16px)); border:1px solid var(--ui-edge); border-radius:6px; background:var(--ui-surface); box-shadow:0 6px 25px #203b3326; overflow:auto; max-height:70%; }
      .terminal-chart.tools-open .chart-tools { display:block; }
      .terminal-chart .overlay-controls { flex-wrap:wrap; background:var(--ui-surface); overflow:visible; }
      .terminal-chart .overlay-controls span { white-space:normal; width:100%; margin:0; padding:2px 0; }
      .terminal-chart .engine-read { background:var(--ui-surface); }
      .terminal-chart .fill-key { display:none; }
      .terminal-chart.tools-open .fill-key { display:block; position:absolute; bottom:28px; left:8px; right:calc(var(--rail) + 10px); z-index:8; max-height:30%; overflow:auto; border:1px solid var(--ui-edge); background:var(--ui-surface); }
      .terminal-chart .fill-readout { position:absolute; z-index:7; left:8px; right:calc(var(--rail) + 10px); bottom:125px; max-height:100px; overflow:auto; background:#b9d4b2f2; border:1px solid var(--ui-edge); border-radius:4px; }
      .indicator-legend { flex:none; width:var(--rail); box-sizing:border-box; padding:9px 8px; border-left:1px solid var(--ui-edge); background:var(--ui-surface); overflow:auto; color:var(--ui-ink); font:11px system-ui,sans-serif; font-variant-numeric:tabular-nums; }
      .level-list > strong { display:block; font-size:10px; letter-spacing:.04em;margin-bottom:6px }
      .indicator-legend-row { display:flex; align-items:center; justify-content:space-between; gap:5px; min-height:23px; padding:3px 4px; border-left:2px solid; border-bottom:1px solid var(--ui-edge); }
      .indicator-legend-row span { font-size:10px; }.indicator-legend-row b { font-size:11px; font-weight:600; }
      @media(max-width:700px) {
        .terminal-chart .chart-stage {flex-direction:column}
        .indicator-legend {width:100%;padding:0;max-height:32%;border:0}
        .panel-switch {top:0;margin:0}
        .level-list {display:none}
        .terminal-chart.tools-open .level-list {display:block;position:absolute;right:0;z-index:8;bottom:0;max-height:26%;width:148px;overflow:auto;padding:5px;background:var(--ui-surface);border:1px solid var(--ui-edge)}
        .terminal-chart .fill-readout {right:8px}
      }
    `,
  ],
})
export class NiftyChartComponent implements AfterViewInit, OnChanges, OnDestroy {
  @Input({ required: true }) snapshot: TradingWorkspaceSnapshot | null = null;
  @Input() timeframeMinutes = 5;
  @Input() terminal = false;
  @Input() controlsOpen = false;
  @Input() displayNow = Date.now();
  @Input() marketRead?:MarketRead;
  @Input() panelOpen=true;
  @Input() desk?:StrategyDesk;
  readonly collapse=output<void>();
  protected readonly strategyOptions=strategyOptions;
  protected strategyTab=true;
  protected get showStrategies(){return !!this.desk && this.strategyTab && this.terminal;}
  readonly indicatorChange=output<ChartOverlayVisibility>();
  protected readonly marketOptions=marketOptions;
  protected get showRead(){return this.terminal && (this.visibility.opportunity||marketFields.some(f=>this.visibility[f.key]));}
  private livePriceLine:IPriceLine|null=null;
  @ViewChild('chart', { static: true }) chartElement!: ElementRef<HTMLDivElement>;

  private chart: IChartApi | null = null;
  private series: ISeriesApi<'Candlestick'> | null = null;
  private volumeSeries: ISeriesApi<'Histogram'> | null = null;
  private emaFastSeries: ISeriesApi<'Line'> | null = null;
  private emaSlowSeries: ISeriesApi<'Line'> | null = null;
  private vwapSeries: ISeriesApi<'Line'> | null = null;
  private trendSeries: Partial<Record<keyof TrendPoint, ISeriesApi<'Line'>>> = {};
  protected trendText = '';
  private markerApi: ISeriesMarkersPluginApi<Time> | null = null;
  private readonly tradeMarkers = new ChartTradeMarkers();
  private readonly directionLayer = new ChartDirectionLayer();
  private formingMinute = new FormingMinute();
  private directionBase: {
    read: ReturnType<typeof chartDirection>;
    history: ReturnType<typeof directionHistory>;
    closed: WorkspaceCandle[];
    marks: ReturnType<typeof chartTrendIndicators>['marks'];
    zones: PriceZone[];
    last?: CandlestickData<Time>;
  } | null = null;
  private preview: {quote:FormingQuote; bar:Time|null} | null = null;
  protected readonly direction = signal<ReturnType<typeof chartDirection> | null>(null);
  protected readonly directionOptions = [
    {key:'direction',label:'1m / 5m / 15m',tip:'Live uses two complete candles and the forming one. Closed uses three completed candles. Below 20/100 is sideways. A dash means insufficient data.'},
    {key:'phase',label:'Market phase',tip:'5m direction with 15m context. A counter-move on 1m is a pullback or bounce.'},
    {key:'strength',label:'Trend strength',tip:'0–100 directional efficiency on the selected interval. Changes of up to 3 points are stable.'},
    {key:'zones',label:'Support / resistance',tip:'Dashed: forming, testing or crossing a zone. Only a completed candle confirms or removes it.'},
    {key:'trendStrip',label:'Trend history',tip:'Green: bullish, grey: sideways, red: bearish. The lighter end updates live. Gaps are blank.'},
  ] as const;
  private priceLines: IPriceLine[] = [];
  protected readonly legendLevels = signal<{title:string;price:number;color:string}[]>([]);
  private axisLevels: {title:string;price:number;color:string}[] = [];
  protected axisCaption(title:string):string {
    if(title.endsWith('TRIGGER'))return 'TRIGGER';
    if(title.endsWith('INVALIDATION'))return 'INVALID';
    if(title.endsWith('OBJECTIVE'))return 'OBJECTIVE';
    return title;
  }
  private hasFittedContent = false;
  private renderedTimeframeMinutes = 0;
  private renderedInstrument = '';
  private renderedSessionDate: string | null = null;
  protected rangeText = '';
  protected readonly fills = signal<ReturnType<typeof chartTradeFills>>([]);
  private readonly hovered = signal<number|null>(null);
  private readonly pinned = signal<number|null>(null);
  private confirmationSeries: ISeriesApi<'Line'> | null = null;
  protected readonly clock = new Intl.DateTimeFormat('en-IN',{ timeZone:'Asia/Kolkata',hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false });
  protected timeIst(iso:string) { return this.clock.format(Date.parse(iso)); }
  protected humanize(value:string) { return value.replace(/([a-z])([A-Z])/g,'$1 $2'); }
  protected get selectedFills() { return this.fills().filter(f=>f.time===(this.hovered() ?? this.pinned())); }
  protected fillDetail(f:ReturnType<typeof chartTradeFills>[number]) {
    return [f.contract, this.timeIst(f.eventTimeUtc)+' IST',
      (f.kind==='exit'?'Final exit ₹':'Entry ₹')+f.eventPrice.toFixed(2),
      ...(f.kind==='entry' ? f.evidence ?? [] : [])].join(' · ');
  }
  protected visibility = this.readVisibility();

  ngAfterViewInit(): void {
    this.chart = createChart(this.chartElement.nativeElement, {
      autoSize: true,
      layout: { background: { type: ColorType.Solid, color: chartPalette.background }, textColor: chartPalette.text },
      grid: { vertLines: { color: chartPalette.grid }, horzLines: { color: chartPalette.grid } },
      rightPriceScale: { borderColor: chartPalette.edge, alignLabels:true, minimumWidth:this.terminal ? 72 : 0 },
      localization: { timeFormatter: formatCrosshairTimeIst },
      timeScale: {
        borderColor: chartPalette.edge,
        timeVisible: true,
        secondsVisible: false,
        tickMarkFormatter: formatChartTimeIst,
      },
      crosshair: { vertLine: { color: chartPalette.crosshair }, horzLine: { color: chartPalette.crosshair } },
      handleScroll: {
        mouseWheel: false,
        pressedMouseMove: true,
        horzTouchDrag: true,
        vertTouchDrag: false,
      },
    });
    this.series = this.chart.addSeries(CandlestickSeries, {
      upColor: chartPalette.up,
      downColor: chartPalette.down,
      borderVisible: false,
      wickUpColor: chartPalette.up,
      wickDownColor: chartPalette.down,
      lastValueVisible:true,
    });
    this.series.attachPrimitive(this.tradeMarkers);
    this.series.attachPrimitive(this.directionLayer);
    this.chart.subscribeCrosshairMove(e=>this.hovered.set(typeof e.time==='number'?e.time:null));
    this.chart.subscribeClick(e=>this.pinned.set(typeof e.time==='number' && this.fills().some(f=>f.time===e.time)?e.time:null));
    this.confirmationSeries = this.chart.addSeries(LineSeries,{color:'#895d19',lineStyle:LineStyle.Dashed,
      lineWidth:2,lastValueVisible:false,priceLineVisible:false,crosshairMarkerVisible:false,pointMarkersVisible:true});
    this.series.priceScale().applyOptions({ scaleMargins: { top: 0.08, bottom: 0.24 } });
    this.volumeSeries = this.chart.addSeries(HistogramSeries, {
      priceFormat: { type: 'volume' },
      priceScaleId: 'volume',
      lastValueVisible: false,
      priceLineVisible: false,
    });
    this.emaFastSeries = this.chart.addSeries(LineSeries, { title:this.terminal?'':'EMA9', color:'#54a86d', lineWidth:1, lastValueVisible:!this.terminal, priceLineVisible:false });
    this.emaSlowSeries = this.chart.addSeries(LineSeries, { title:this.terminal?'':'EMA21', color:'#286f46', lineWidth:1, lastValueVisible:!this.terminal, priceLineVisible:false });
    this.vwapSeries = this.chart.addSeries(LineSeries, { title:this.terminal?'':'VWAP', color:'#b38a16', lineWidth:2, lastValueVisible:!this.terminal, priceLineVisible:false });
    for (const [key, title, color] of [
      ['support','Swing low','#287da1'], ['resistance','Swing high','#8c5bb4'],
      ['chandelierUp','CH up (22,3)','#15806b'], ['chandelierDown','CH down (22,3)','#b66a24']]) {
      this.trendSeries[key as keyof TrendPoint] = this.chart.addSeries(LineSeries, {
        title:this.terminal?'':title,color,lineWidth:1,lineStyle:LineStyle.Dashed,lineType:LineType.WithSteps,
        lastValueVisible:!this.terminal,priceLineVisible:false,crosshairMarkerVisible:false});
    }
    this.layoutVolume();
    this.render();
    this.renderLivePrice();
  }

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['marketRead'] && Object.keys(changes).length===1) return;
    if (changes['terminal']) { this.visibility=this.readVisibility(); this.layoutVolume(); }
    if (changes['timeframeMinutes']) this.hasFittedContent = false;
    const prior=changes['snapshot']?.previousValue as TradingWorkspaceSnapshot|undefined;
    const quoteOnly=prior && this.snapshot && Object.keys(this.snapshot).every(key=>key==='indexQuote' ||
      this.snapshot![key as keyof TradingWorkspaceSnapshot]===prior[key as keyof TradingWorkspaceSnapshot]);
    if ((changes['snapshot'] && !quoteOnly) || changes['timeframeMinutes'] || changes['terminal']) this.render();
    this.renderLivePrice();
  }

  private renderLivePrice():void {
    if(!this.series)return;
    const quote=this.snapshot?.indexQuote;
    const snapshotSource=this.snapshot?.chartDisplay?.timestampUtc ?? this.snapshot?.lastMarketTimestampUtc;
    const newerSnapshot=!!quote && !!snapshotSource && Date.parse(snapshotSource)>Date.parse(quote.sourceAtUtc);
    const fresh=quote && (!this.snapshot?.marketCode || quote.market===this.snapshot.marketCode) &&
      !newerSnapshot && indexQuoteFresh(quote,this.displayNow);
    const snapshotQuote=!fresh && this.snapshot ? indexChange(this.snapshot,this.displayNow) : null;
    const price=fresh ? quote.price : snapshotQuote?.fresh ? snapshotQuote.price : null;
    const timestamp=fresh ? quote.sourceAtUtc : snapshotQuote?.timestampUtc;
    this.renderForming(price!=null && timestamp ? {price,time:Date.parse(timestamp)} : null);
    this.axisLevels=this.axisLevels.filter(v=>v.title!=='LIVE');
    if(price==null){
      if(this.livePriceLine)this.series.removePriceLine(this.livePriceLine);
      this.livePriceLine=null;
      // A frozen candle must not masquerade as the current quote.
      this.series.applyOptions({lastValueVisible:false,priceLineVisible:false});
      return;
    }
    this.series.applyOptions({lastValueVisible:false,priceLineVisible:false});
    const options={price,title:'LIVE',color:'#21734b',lineWidth:1 as const,
      lineStyle:LineStyle.Dotted,axisLabelVisible:true};
    if(this.livePriceLine)this.livePriceLine.applyOptions(options);
    else this.livePriceLine=this.series.createPriceLine(options);
    this.axisLevels.push({title:'LIVE',price,color:'#21734b'});
  }

  // Fast quote path. Only the last displayed bar is provisional; a full
  // workspace render replaces it from source data, never the other way round.
  private renderForming(quote:FormingQuote|null):void {
    const base=this.directionBase;
    if(!base || !this.snapshot || !this.series)return;
    const freshMinute=quote && Math.floor(quote.time/60000)>=Math.floor(this.displayNow/60000);
    if(freshMinute && this.preview?.quote.time===quote.time && this.preview.quote.price===quote.price)return;
    const minute=freshMinute ? this.formingMinute.update(this.snapshot.candles,quote) : null;
    if(!minute || !quote){
      if(!this.preview)return;
      this.restoreCandle();
      this.preview=null;
      this.direction.set(base.read);
      this.directionLayer.setData(this.visibility.trendStrip ? base.history : [],base.zones);
      this.updateLegend(base.zones);
      return;
    }
    const {read,candle,tail}=formingDirection(this.snapshot.candles,minute,this.timeframeMinutes,base.history,quote.time);
    const time=candle ? Date.parse(candle.openTimeUtc)/1000 as Time : null;
    if(this.preview && this.preview.bar!==time)this.restoreCandle();
    if(candle && time!=null){
      const {open,high,low,close}=candle;
      this.series.update({time,open,high,low,close});
    }
    this.preview={quote,bar:time};
    const zones=this.visibility.zones && candle && tail
      ? formingZones(base.closed,base.marks,base.zones,candle) : [];
    this.direction.set(read);
    this.directionLayer.setData(this.visibility.trendStrip ? base.history : [], zones,
      this.visibility.trendStrip ? tail : null);
    this.updateLegend(zones);
  }

  private restoreCandle():void {
    const last=this.directionBase?.last;
    if(!this.series || this.preview?.bar==null)return;
    if(last && this.preview.bar===last.time)this.series.update(last);
    else this.series.pop(1);
  }

  private updateLegend(zones:PriceZone[]):void {
    const levels=this.axisLevels.filter(l=>l.title!=='LIVE');
    for(const zone of zones)levels.push({
      title:zone.preview ? zone.title+' · '+zone.preview : zone.title,
      price:zone.price,color:zoneColor(zone)});
    this.legendLevels.set(levels.sort((a,b)=>b.price-a.price));
  }

  ngOnDestroy(): void {
    this.series?.detachPrimitive(this.tradeMarkers);
    this.series?.detachPrimitive(this.directionLayer);
    this.chart?.remove();
    this.chart=null;
  }

  private render(): void {
    if (!this.series || !this.chart) return;
    this.preview=null;
    this.directionBase=null;
    if (!this.snapshot) {
      this.formingMinute=new FormingMinute();
      this.direction.set(null);
      this.directionLayer.setData([],[]);
      this.legendLevels.set([]);
      this.fills.set([]);
      this.tradeMarkers.setData([], []);
      return;
    }

    const instrumentIdentity = `${this.snapshot.exchange}:${this.snapshot.instrument}`;
    if (instrumentIdentity !== this.renderedInstrument) {
      this.formingMinute=new FormingMinute();
      this.hasFittedContent = false;
      this.renderedInstrument = instrumentIdentity;
      this.pinned.set(null); this.hovered.set(null);
      this.renderedSessionDate = null;
    }
    const displayCandles = aggregateCandles(this.snapshot.candles, this.timeframeMinutes);
    const latestSessionDate = latestIstSessionDate(displayCandles);
    const candles: CandlestickData<Time>[] = displayCandles.map((value) => ({
      time: Math.floor(new Date(value.openTimeUtc).getTime() / 1000) as Time,
      open: value.open,
      high: value.high,
      low: value.low,
      close: value.close,
    }));
    this.series.setData(candles);
    const market = this.snapshot.marketCode?.toLowerCase() ?? (this.snapshot.exchange === 'BSE' ? 'sensex' : 'nifty');
    const mark = 'desk:chart-request:' + market;
    const candleDirectionByTime = new Map(
      displayCandles.map((value) => [
        Math.floor(new Date(value.openTimeUtc).getTime() / 1000),
        value.close >= value.open,
      ]),
    );
    const volumeBars = aggregateVolumeBars(
      this.snapshot.futuresVolume ?? [],
      this.timeframeMinutes,
    );
    const volume: HistogramData<Time>[] = volumeBars.map((value) => {
      const time = Math.floor(new Date(value.openTimeUtc).getTime() / 1000);
      return {
        time: time as Time,
        value: value.volume,
        color: candleDirectionByTime.get(time) === false ? '#ff5d6870' : '#28d17c70',
      };
    });
    this.volumeSeries?.setData(volume);
    const lineData = (points:{openTimeUtc:string;value:number}[]):LineData<Time>[] => points.map(value => ({
      time: Math.floor(new Date(value.openTimeUtc).getTime()/1000) as Time, value:value.value,
    }));
    const fast=ema(displayCandles,9), slow=ema(displayCandles,21);
    const vwap=this.snapshot.chartDisplay ? [] : sessionVwap(displayCandles,volumeBars);
    this.emaFastSeries?.setData(lineData(fast));
    this.emaSlowSeries?.setData(lineData(slow));
    this.vwapSeries?.setData(lineData(vwap));
    this.emaFastSeries?.applyOptions({visible:this.visibility.ema});
    this.emaSlowSeries?.applyOptions({visible:this.visibility.ema});
    this.vwapSeries?.applyOptions({visible:this.visibility.vwap});
    const closed = closedIndicatorCandles(this.snapshot.candles, this.timeframeMinutes);
    const trends = chartTrendIndicators(closed);
    const needsSummary=this.visibility.direction || this.visibility.phase || this.visibility.strength || this.visibility.zones;
    const history = this.terminal && (needsSummary || this.visibility.trendStrip) ? directionHistory(closed) : [];
    const read = this.terminal && (needsSummary || this.visibility.trendStrip) ? chartDirection(this.snapshot.candles,this.timeframeMinutes,history) : null;
    this.direction.set(read);
    const zones = read && this.visibility.zones && read.strength!=null ? confirmedZones(closed,trends.marks) : [];
    if(read)this.directionBase={read,history,closed,marks:trends.marks,zones,last:candles.at(-1)};
    this.directionLayer.setData(this.visibility.trendStrip ? history : [],zones);
    if (this.visibility.adx && !this.trendSeries.adx) {
      for (const [key, title, color] of [['adx','ADX 14','#7952a6'],['plus','+DI','#18804b'],['minus','−DI','#c54750']])
        this.trendSeries[key as keyof TrendPoint] = this.chart.addSeries(LineSeries, {
          title,color,lineWidth:1,priceLineVisible:false,priceFormat:{type:'price',precision:1,minMove:.1}},1);
      this.chart.panes()[1]?.setHeight(90);
    } else if (!this.visibility.adx && this.trendSeries.adx) {
      for (const key of ['adx','plus','minus'] as const) {
        this.chart.removeSeries(this.trendSeries[key]!); delete this.trendSeries[key];
      }
    }
    for (const [key, series] of Object.entries(this.trendSeries)) {
      const data:(LineData<Time>|WhitespaceData<Time>)[] = trends.points.map(point=>{
        const value = point[key as keyof TrendPoint];
        const time = Math.floor(Date.parse(point.openTimeUtc)/1000) as Time;
        return typeof value === 'number' ? {time,value} : {time};
      });
      series.setData(data);
      series.applyOptions({visible:key === 'support' || key === 'resistance' ? this.visibility.structure && (!this.terminal || this.visibility.structureHistory) :
        key.startsWith('chandelier') ? this.visibility.chandelier : this.visibility.adx});
    }
    const latest = trends.points.at(-1);
    this.trendText = [this.visibility.structure ? latest?.structure ?? 'Structure warming up' : '',
      this.visibility.adx ? latest?.adx == null ? 'ADX warming up' : `ADX ${latest.adx.toFixed(1)} · +DI ${latest.plus!.toFixed(1)} / −DI ${latest.minus!.toFixed(1)}` : '',
      this.visibility.chandelier && latest?.chandelierUp == null ? 'Chandelier warming up' : '',
      latest ? `Closed ${this.timeIst(new Date(Date.parse(latest.openTimeUtc)+this.timeframeMinutes*60000).toISOString())}` : '']
      .filter(Boolean).join(' · ');
    this.priceLines.forEach((line) => this.series?.removePriceLine(line));
    this.priceLines = [];
    this.axisLevels=[];
    const addLabel=(title:string,price:number|null|undefined,color:string)=>{if(price!=null && Number.isFinite(price))this.axisLevels.push({title,price,color});};
    if(this.visibility.ema){addLabel('EMA9',fast.at(-1)?.value,'#418253');addLabel('EMA21',slow.at(-1)?.value,'#286f46');}
    if(this.visibility.vwap && !this.snapshot.chartDisplay) addLabel('VWAP',vwap.at(-1)?.value,'#95731c');
    if(this.visibility.structure && (!this.terminal || this.visibility.structureHistory)){addLabel('Swing low',latest?.support,'#287da1');addLabel('Swing high',latest?.resistance,'#8c5bb4');}
    if(this.visibility.chandelier){addLabel('CH up',latest?.chandelierUp,'#15806b');addLabel('CH down',latest?.chandelierDown,'#b66a24');}
    const levels=chartLevels(this.snapshot.candles);
    this.rangeText=levels ? `Range ${levels.dayRange.toFixed(2)} · ${levels.dayRangePercent.toFixed(2)}%` : '';
    if(this.visibility.openingRange && levels?.openingRangeHigh==null) this.rangeText += ' · Opening range unavailable (09:15–09:30 IST)';
    const levelLine=(price:number|null,title:string,color:string,style:LineStyle=LineStyle.Dashed):void=>{
      if(price==null)return;
      addLabel(title,price,color);
      this.priceLines.push(this.series!.createPriceLine({price,color,lineWidth:1,lineStyle:style,title,axisLabelVisible:!this.terminal}));
    };
    if(this.terminal && this.visibility.structure && !this.visibility.structureHistory){
      const covered=(price:number|undefined)=>price!=null && zones.some(z=>Math.abs(z.price-price)<=z.radius);
      if(!covered(latest?.support))levelLine(latest?.support ?? null,'Swing low','#6b95a780',LineStyle.Dotted);
      if(!covered(latest?.resistance))levelLine(latest?.resistance ?? null,'Swing high','#9987ad80',LineStyle.Dotted);
    }
    if(levels&&this.visibility.day){levelLine(levels.dayHigh,'DAY HIGH',this.terminal?'#79a18a80':'#2ad18a',this.terminal?LineStyle.Dotted:LineStyle.Dashed);levelLine(levels.dayLow,'DAY LOW',this.terminal?'#ad878780':'#ff7380',this.terminal?LineStyle.Dotted:LineStyle.Dashed);}
    if(levels&&this.visibility.previous){levelLine(levels.previousHigh,'PREV HIGH','#679476');levelLine(levels.previousLow,'PREV LOW','#679476');levelLine(levels.previousClose,'PREV CLOSE','#879c89',LineStyle.Dotted);}
    if(levels&&this.visibility.openingRange){levelLine(levels.openingRangeHigh,'OR HIGH','#ae8b35');levelLine(levels.openingRangeLow,'OR LOW','#ae8b35');}
    const overlay = this.latestOverlay();
    if (overlay && !(overlay.entry===overlay.target && overlay.entry===overlay.stopLoss)) {
      const entry = overlay.entry;
      const lineTitles = chartPriceLineTitles(this.snapshot, overlay.direction);
      addLabel(lineTitles.entry,entry,'#a07f19');addLabel(lineTitles.stop,overlay.stopLoss,'#c44c57');addLabel(lineTitles.target,overlay.target,'#218255');
      this.priceLines.push(
        this.series.createPriceLine({
          price: entry,
          color: '#f2c94c',
          lineWidth: 2,
          title: lineTitles.entry,
          axisLabelVisible:!this.terminal,
        }),
        this.series.createPriceLine({
          price: overlay.stopLoss,
          color: '#ff5d68',
          lineWidth: 2,
          title: lineTitles.stop,
          axisLabelVisible:!this.terminal,
        }),
        this.series.createPriceLine({
          price: overlay.target,
          color: '#28d17c',
          lineWidth: 2,
          title: lineTitles.target,
          axisLabelVisible:!this.terminal,
        }),
      );
    }
    const decision = this.snapshot.chartDisplay ? null : this.snapshot.engineRead;
    const when = decision ? Date.parse(decision.candleTimeUtc) : NaN;
    const index = displayCandles.findIndex(c=>{const start=Date.parse(c.openTimeUtc);return start<=when && when<start+c.intervalSeconds*1000;});
    const price = decision?.indexConfirmationLevel;
    const segment = index>=0 && price!=null && price>0 ? displayCandles.slice(index,index+2)
      .filter(c=>Date.parse(c.openTimeUtc)-Date.parse(displayCandles[index].openTimeUtc)<=displayCandles[index].intervalSeconds*1000)
      .map(c=>({time:(Date.parse(c.openTimeUtc)/1000) as Time,value:price})) : [];
    this.confirmationSeries?.setData(segment);
    const fills = chartTradeFills(this.snapshot.overlays, displayCandles, this.snapshot.historicalChartEntries ?? []);
    this.fills.set(fills);
    this.tradeMarkers.setData(fills, displayCandles);
    const markers:SeriesMarker<Time>[] = [];
    if (this.visibility.structure && (!this.terminal || this.visibility.structureHistory)) markers.push(...trends.marks.map(m=>({time:Math.floor(Date.parse(m.openTimeUtc)/1000) as Time,
      position:m.above?'aboveBar' as const:'belowBar' as const, color:'#526b88',shape:'circle' as const,size:this.terminal ? 0.55 : 1,
      text:m.text})));
    markers.sort((a,b)=>Number(a.time)-Number(b.time));
    if (this.markerApi) this.markerApi.setMarkers(markers);
    else this.markerApi = createSeriesMarkers(this.series, markers);
    if (candles.length && (
      !this.hasFittedContent ||
      this.renderedTimeframeMinutes !== this.timeframeMinutes ||
      this.renderedSessionDate === null ||
      (latestSessionDate !== null && latestSessionDate > this.renderedSessionDate)
    )) {
      const sessionMinutes = this.snapshot.exchange === 'MCX' ? 870 : 375;
      const initialRange = currentSessionLogicalRange(
        displayCandles,
        this.timeframeMinutes,
        sessionMinutes,
        volume.map((bar) => new Date((bar.time as number) * 1000).toISOString()),
      );
      if (initialRange) {
        this.chart.timeScale().setVisibleLogicalRange(initialRange);
      }
      this.hasFittedContent = true;
      this.renderedTimeframeMinutes = this.timeframeMinutes;
      this.renderedSessionDate = latestSessionDate;
    }
    this.updateLegend(zones);
    const started = candles.length ? performance.getEntriesByName(mark, 'mark').at(-1) : undefined;
    if (started) {
      const ready = 'desk:chart-series-ready:' + market;
      performance.clearMeasures(ready);
      performance.measure(ready, mark);
      performance.clearMarks(mark);
      // Include the chart library's scheduled canvas draw and a visible frame.
      requestAnimationFrame(() => requestAnimationFrame(() => {
        if (!this.chart || this.renderedInstrument !== instrumentIdentity || document.hidden) return;
        const name = 'desk:index-switch-visible:' + market;
        performance.clearMeasures(name);
        performance.measure(name, { start: started.startTime, end: performance.now() });
      }));
    }
  }

  protected toggle(key:keyof ChartOverlayVisibility):void {
    this.visibility={...this.visibility,[key]:!this.visibility[key]};
    if(key==='trendStrip')this.layoutVolume();
    if(key==='structureHistory' && this.visibility.structureHistory)this.visibility.structure=true;
    this.saveVisibility();
    if(strategyOptions.some(o=>o.key===key)) {
      if(this.visibility[key])this.strategyTab=true;
      return;
    }
    this.render();
    this.renderLivePrice();
  }

  protected resetIndicators():void {
    this.visibility=chartIndicatorDefaults(this.terminal);this.layoutVolume();this.saveVisibility();this.render();this.renderLivePrice();
  }
  private layoutVolume():void {
    this.chart?.priceScale('volume').applyOptions({
      scaleMargins:{top:0.82,bottom:this.visibility.trendStrip ? 0.035 : 0}, borderVisible:false,
    });
  }
  private saveVisibility():void {
    if(this.terminal)this.indicatorChange.emit(this.visibility);
    try { localStorage.setItem(this.terminal ? terminalIndicatorKey : 'sarthi.chartOverlays',JSON.stringify(this.visibility)); } catch { /* Keep in-memory controls usable. */ }
  }

  private readVisibility():ChartOverlayVisibility {
    return savedChartIndicators(this.terminal);
  }

  private latestOverlay(): WorkspaceTradeOverlay | null {
    if (this.snapshot?.exchange === 'MCX') return null;
    return this.snapshot?.overlays?.find(trade => this.isActiveOptionTrade(trade)) ?? null;
  }

  private isActiveOptionTrade(trade: WorkspaceTradeOverlay): boolean {
    return trade.fillPrice !== null && trade.exitTimeUtc === null &&
      (trade.lifecycleStatus.startsWith('Active') || trade.lifecycleStatus === 'Entry filled') &&
      (trade.executionInstrument?.endsWith('CE') || trade.executionInstrument?.endsWith('PE') ||
        trade.executionInstrumentType?.includes('Option')) === true;
  }

}
