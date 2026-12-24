import {Component, Input} from '@angular/core';
import type {ChartOverlayVisibility} from './chart-indicator-preferences';
import type {MarketRead} from './market-read';

export const marketFields=[
  {key:'maturity',name:'Trend age',label:'Trend maturity',tip:'Consecutive five-minute direction readings, including the forming candle.'},
  {key:'pullback',name:'Pullback',label:'Pullback vs reversal',tip:'Short-term direction versus the prevailing trend and recent high or low.'},
  {key:'breakout',name:'Breakout',label:'Breakout quality',tip:'A live test is not a confirmed break. Holding requires a close beyond the prior range.'},
  {key:'premium',name:'Premium',label:'Premium confirmation',tip:'Index vs matched near-the-money CE and PE prices over approximately 15 seconds, not necessarily your held strike.'},
  {key:'agreement',name:'Indexes',label:'Index agreement',tip:'Compare Nifty and Sensex direction using synchronized forming 5m candles.'},
] as const;
export const marketOptions=[...marketFields,
  {key:'opportunity',label:'Opportunity tracker',tip:'Current position, pending watch or most recent engine decision.'},
  {key:'tradeHealth',label:'Trade health',tip:'Open position: compares 5m direction and premium vs fill and stop. Not broker protection status.'}
] as const;

@Component({
  selector:'app-market-read',
  standalone:true,
  template:`
    <div class="heading"><b>MARKET READ</b><small>{{data?.live?'Live · 5m':'5m pending'}}</small></div>
    @if (options.opportunity) {
      <button type="button" class="tracker" [attr.aria-expanded]="selected==='opportunity'"
        (click)="toggle('opportunity')" [title]="data?.opportunity?.detail || ''" [attr.data-tone]="data?.opportunity?.tone">
        <b>{{data?.opportunity?.text || 'Waiting'}}</b>
        <span [class.full]="selected==='opportunity'">{{data?.opportunity?.detail || 'Waiting for engine status'}}</span>
      </button>
    }
    <div class="rows">
      @for (field of fields;track field.key) {
        @if (options[field.key]) {
          @let value=data?.[field.key];
          <button type="button" class="item" [attr.aria-expanded]="selected===field.key"
            (click)="toggle(field.key)" [title]="value?.detail || field.tip">
            <span>{{field.name}}</span><b [attr.data-tone]="value?.tone">{{value?.text || '—'}}</b>
          </button>
          @if (selected===field.key) { <div class="detail">{{value?.detail || field.tip}}</div> }
        }
      }
    </div>
  `,
  styles:`
    :host {display:block;margin-bottom:9px;padding-bottom:9px;border-bottom:1px solid var(--ui-edge);color:var(--ui-ink);font:11.5px/1.3 system-ui,sans-serif}
    .heading,.item {display:flex;align-items:center;justify-content:space-between;gap:3px}
    .heading {font-size:10px;letter-spacing:.045em;margin-bottom:6px}
    small,.detail,.tracker span {font-size:11px;letter-spacing:normal;color:var(--ui-muted)}
    :host button {width:100%;min-width:0;text-align:left;cursor:pointer;color:inherit;font:inherit;border:0;background:transparent}
    :host .tracker {display:grid;gap:2px;border-left:3px solid #11673e;padding:6px 7px;background:var(--ui-raised);border-radius:4px;margin-bottom:4px}
    .tracker b {font-size:12px;overflow-wrap:anywhere}
    .tracker span,.detail {overflow-wrap:anywhere}
    .tracker span:not(.full) {display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}
    :host .item {padding:4px 1px;min-height:25px;border-bottom:1px solid var(--ui-edge)}
    .item b {font-weight:600;text-align:right}
    .item:last-child {border:0}
    :host button:hover,:host button[aria-expanded=true] {background:var(--ui-hover)}
    .detail {padding:4px}
    [data-tone=up] {color:#075d38}
    [data-tone=down] {color:#a5283b}
    :host [data-tone=caution] {color:#75500c;border-left-color:#966200}
    @media(max-width:700px){
      :host {margin:0;border:0;padding:4px 7px;font-size:11px}
      .heading {display:none}
      :host .tracker {display:flex;align-items:center;gap:8px;padding:3px 6px}
      .tracker b {flex:none;max-width:48%;font-size:11px}
      .tracker span:not(.full) {-webkit-line-clamp:1}
      .rows {display:grid;grid-template-columns:repeat(auto-fit,minmax(98px,1fr));gap:1px 5px}
      :host .item {flex-direction:column;align-items:flex-start;gap:0;padding:2px;border:0}
      .item b {text-align:left}
      .detail {grid-column:1/-1;order:1}
    }
  `
})
export class MarketReadComponent {
  @Input({required:true}) options!:ChartOverlayVisibility;
  @Input() data?:MarketRead;
  protected readonly fields=marketFields;
  protected selected='';
  protected toggle(key:string){this.selected=this.selected===key?'':key;}
}
