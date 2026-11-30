import type {ISeriesPrimitive, IPrimitivePaneRenderer, IPrimitivePaneView, SeriesAttachedParameter, Time} from 'lightweight-charts';
import type {WorkspaceCandle} from './trading-workspace';
import type {ChartTradeFill} from './chart-entry-fills';
import {chartPalette} from './chart-palette';

/** Display-only pane primitive: redraws with the chart's own pan/zoom/price scale. */
export class ChartTradeMarkers implements ISeriesPrimitive<Time> {
  private attachedTo: SeriesAttachedParameter<Time> | null = null;
  private fills: readonly ChartTradeFill[] = [];
  private bars = new Map<number, WorkspaceCandle>();
  private timer: ReturnType<typeof setInterval> | null = null;
  private dim = false;
  private motion: MediaQueryList | null = null;
  private readonly onVisibility = () => this.syncAnimation();
  private readonly onMotion = () => this.syncAnimation();
  private readonly view: IPrimitivePaneView = {
    zOrder: () => 'top',
    renderer: () => ({draw: target => this.draw(target)}),
  };

  attached(param: SeriesAttachedParameter<Time>): void {
    this.attachedTo = param;
    this.motion = typeof matchMedia === 'function' ? matchMedia('(prefers-reduced-motion: reduce)') : null;
    this.motion?.addEventListener('change', this.onMotion);
    document.addEventListener('visibilitychange', this.onVisibility);
    this.syncAnimation();
  }

  detached(): void {
    this.stopTimer();
    this.motion?.removeEventListener('change', this.onMotion);
    document.removeEventListener('visibilitychange', this.onVisibility);
    this.attachedTo = null;
    this.motion = null;
  }

  setData(fills: readonly ChartTradeFill[], bars: readonly WorkspaceCandle[]): void {
    this.fills = fills;
    this.bars = new Map(bars.map(bar => [Date.parse(bar.openTimeUtc) / 1000, bar]));
    this.syncAnimation();
  }

  paneViews(): readonly IPrimitivePaneView[] { return [this.view]; }

  private stopTimer(): void {
    if (this.timer != null) clearInterval(this.timer);
    this.timer = null;
    this.dim = false;
  }

  private syncAnimation(): void {
    if (!this.attachedTo || !this.fills.length || this.motion?.matches || document.hidden) this.stopTimer();
    else if (this.timer == null) this.timer = setInterval(() => {
      this.dim = !this.dim;
      this.attachedTo?.requestUpdate();
    }, 800);
    this.attachedTo?.requestUpdate();
  }

  private draw(target: Parameters<IPrimitivePaneRenderer['draw']>[0]): void {
    const attached = this.attachedTo;
    if (!attached) return;
    target.useMediaCoordinateSpace(({context:ctx, mediaSize:size}) => {
      if (size.width < 20 || size.height < 20) return;
      ctx.save();
      ctx.beginPath(); ctx.rect(0,0,size.width,size.height); ctx.clip();
      ctx.font = '800 12px system-ui, sans-serif';
      ctx.textAlign = 'center'; ctx.textBaseline = 'middle';
      const occupied: {x:number;y:number;w:number}[] = [];
      for (const fill of this.fills) {
        const bar = this.bars.get(fill.time);
        const x = attached.chart.timeScale().timeToCoordinate(fill.time as Time);
        if (!bar || x == null || x < 0 || x > size.width) continue;
        const above = fill.kind === 'entry' ? fill.side === 'PE' : fill.side === 'CE';
        const anchor = attached.series.priceToCoordinate(above ? bar.high : bar.low);
        if (anchor == null || anchor < 0 || anchor > size.height) continue;
        const text = fill.kind === 'exit' ? `${fill.side} EXIT` : fill.side;
        const color = fill.kind === 'exit' ? '#854b08' : fill.side === 'CE' ? '#075b32' : '#9f2533';
        const w = Math.min(size.width-4, ctx.measureText(text).width + 14);
        const left = Math.max(2, Math.min(size.width-w-2, x-w/2));
        let y = Math.max(2, Math.min(size.height-21, anchor + (above ? -32 : 13)));
        // Stack nearby labels, including entry/exit pairs within the same candle.
        for (let lane=0; lane<occupied.length+1; lane++) {
          if (!occupied.some(r => left<r.x+r.w+3 && left+w+3>r.x && y<r.y+22 && y+22>r.y)) break;
          const next = y + (above ? -23 : 23);
          y = next<2 || next>size.height-21 ? (above ? size.height-21 : 2) : next;
        }
        occupied.push({x:left,y,w});
        ctx.globalAlpha = this.dim ? .45 : 1;
        ctx.strokeStyle = color; ctx.fillStyle = color; ctx.lineWidth = 1.5;
        ctx.beginPath(); ctx.moveTo(x,anchor); ctx.lineTo(left+w/2,above ? y+19 : y); ctx.stroke();
        ctx.beginPath();
        if (fill.kind === 'exit') ctx.rect(x-3,anchor-3,6,6);
        else {ctx.moveTo(x,anchor);ctx.lineTo(x-4,anchor+(above ? -6 : 6));ctx.lineTo(x+4,anchor+(above ? -6 : 6));ctx.closePath();}
        ctx.fill();
        ctx.fillStyle = chartPalette.background;
        ctx.beginPath();ctx.roundRect(left,y,w,19,3);ctx.fill();ctx.stroke();
        ctx.fillStyle=color;ctx.fillText(text,left+w/2,y+9.5);
      }
      ctx.restore();
    });
  }
}
