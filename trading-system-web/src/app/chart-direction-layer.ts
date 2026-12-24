import type {IPrimitivePaneRenderer, IPrimitivePaneView, ISeriesPrimitive, SeriesAttachedParameter, Time} from 'lightweight-charts';
import {type DirectionBar, type PriceZone, trendColors, zoneColor} from './chart-direction';

// Use the candle pane's coordinates, not a second time axis or an absolutely
// positioned DOM overlay. These marks never contribute to price autoscaling.
export class ChartDirectionLayer implements ISeriesPrimitive<Time> {
  private attachedTo: SeriesAttachedParameter<Time> | null = null;
  private history: readonly DirectionBar[] = [];
  private zones: readonly PriceZone[] = [];
  private tail: DirectionBar|null = null;
  private readonly view: IPrimitivePaneView = {
    zOrder: () => 'bottom',
    renderer: () => ({draw: target => this.draw(target)}),
  };

  attached(param: SeriesAttachedParameter<Time>) { this.attachedTo=param; }
  detached() { this.attachedTo=null; }
  paneViews() { return [this.view]; }

  setData(history: readonly DirectionBar[], zones: readonly PriceZone[], tail: DirectionBar|null=null) {
    this.history=history;
    this.zones=zones;
    this.tail=tail;
    this.attachedTo?.requestUpdate();
  }

  private draw(target: Parameters<IPrimitivePaneRenderer['draw']>[0]) {
    const pane=this.attachedTo;
    if(!pane || (!this.history.length && !this.zones.length && !this.tail))return;
    const scale=pane.chart.timeScale();
    const spacing=scale.options().barSpacing;
    target.useMediaCoordinateSpace(({context:ctx,mediaSize:size})=>{
      ctx.save();
      for(const zone of this.zones) {
        const x=scale.timeToCoordinate(zone.since as Time);
        const y1=pane.series.priceToCoordinate(zone.price+zone.radius);
        const y2=pane.series.priceToCoordinate(zone.price-zone.radius);
        if(x==null || x>=size.width || y1==null || y2==null) continue;
        const left=Math.max(0,x-spacing/2);
        ctx.globalAlpha=zone.preview==='Testing' ? .26 : zone.preview ? .08 : .14;
        ctx.fillStyle=zoneColor(zone);
        ctx.fillRect(left,Math.min(y1,y2),size.width-left,Math.abs(y2-y1));
        if(zone.preview) {
          ctx.globalAlpha=.65;
          ctx.strokeStyle=zoneColor(zone);
          ctx.setLineDash([4,4]);
          ctx.strokeRect(left,Math.min(y1,y2),size.width-left,Math.abs(y2-y1));
        }
      }
      ctx.globalAlpha=1;
      const range=scale.getVisibleRange();
      if(range)for(const bar of this.history) {
        if(bar.time<Number(range.from) || bar.time>Number(range.to)) continue;
        const x=scale.timeToCoordinate(bar.time as Time);
        if(x==null)continue;
        const left=Math.round(x-spacing/2);
        ctx.fillStyle=trendColors[bar.bias];
        ctx.fillRect(left,size.height-5,Math.round(x+spacing/2)-left,5);
      }
      if(this.tail){
        const x=scale.timeToCoordinate(this.tail.time as Time);
        if(x!=null){
          ctx.globalAlpha=.65;
          ctx.fillStyle=trendColors[this.tail.bias];
          ctx.fillRect(Math.round(x-spacing/2),size.height-5,Math.max(1,Math.round(spacing)),5);
        }
      }
      ctx.restore();
    });
  }
}
