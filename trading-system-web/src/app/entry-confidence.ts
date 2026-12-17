import {Component, Input} from '@angular/core';
import {DecimalPipe} from '@angular/common';

export interface EntryConfidence {
  version:string; profile:string; capturedAtUtc:string; score:number; coverage:number;
  factors:{name:string;weight:number;points:number|null;evidence:string}[];
}

export function confidenceText(c?:EntryConfidence|null):string {
  return c ? `Entry confidence: ${c.score}/100 · ${c.profile} ${c.version} · ${c.coverage}% evidence\n`+
    c.factors.map(f=>`${f.name}: ${f.points===null?'—':f.points+'/'+f.weight} · ${f.evidence}`).join('\n') :
    'Entry confidence not recorded';
}

export function band(score:number):string {
  return score>=80?'80–100':score>=60?'60–79':score>=40?'40–59':'Below 40';
}

@Component({
  selector:'app-entry-confidence',
  styles:[`
    :host{display:inline-block;font-variant-numeric:tabular-nums}
    .score{display:inline-block;padding:1px 5px;border-radius:4px;background:var(--ui-raised);font-weight:650;white-space:nowrap;font-size:11px}
    .high{color:#07512e;background:#c9ebd4}.mid{color:#654707;background:#f3e6ac}
    .low{color:#863a00;background:#fbdab4}.weak{color:#8b1f2d;background:#ffdce0}
    summary{cursor:pointer} details{max-width:360px}
    .evidence{font-size:12px;white-space:normal;line-height:1.45;margin:.4rem 0;font-weight:400}
    .evidence div{margin-top:.3rem}
  `],
  template:`
    @if(value;as c){
      @if(expandable){
        <details><summary><span class="score" [class]="tone(c.score)">Confidence {{c.score}}/100</span></summary>
          <div class="evidence">{{c.profile}} {{c.version}} · {{c.coverage}}% evidence
            @for(f of c.factors;track f.name){
              <div><b>{{f.name}} {{f.points===null?'—':f.points+'/'+f.weight}}</b> · {{f.evidence}}</div>
            }
          </div>
        </details>
      }@else{
        <span class="score" [class]="tone(c.score)" [title]="description(c)">Conf {{c.score}}/100</span>
      }
    }@else{<span class="score" title="No entry score was recorded">Not scored</span>}
  `
})
export class EntryConfidenceComponent {
  @Input() value?:EntryConfidence|null;
  @Input() expandable=false;
  readonly description=confidenceText;
  tone(score:number){return score>=80?'high':score>=60?'mid':score>=40?'low':'weak';}
}

export interface ConfidenceResult {
  market:string; closedAtUtc:string|null; netRealisedPnl:number; entryConfidence?:EntryConfidence|null;
}

export function confidenceRows(trades:ConfidenceResult[]){
  const rows=new Map<string,{market:string;profile:string;band:string;closed:number;wins:number;losses:number;net:number}>();
  for(const t of trades){
    if(!t.closedAtUtc)continue;
    const c=t.entryConfidence;
    const profile=c?c.profile+' '+c.version:'Unscored';
    const bucket=c?band(c.score):'Not scored';
    const key=[t.market,profile,bucket].join('|');
    const row=rows.get(key)??{market:t.market,profile,band:bucket,closed:0,wins:0,losses:0,net:0};
    row.closed++;row.net+=t.netRealisedPnl;
    if(t.netRealisedPnl>0)row.wins++;
    if(t.netRealisedPnl<0)row.losses++;
    rows.set(key,row);
  }
  const order=['80–100','60–79','40–59','Below 40','Not scored'];
  return [...rows.values()].sort((a,b)=>a.market.localeCompare(b.market)||a.profile.localeCompare(b.profile)||
    order.indexOf(a.band)-order.indexOf(b.band));
}

export interface SwingConfidence extends ConfidenceResult {tradeId:string;symbol:string}

@Component({
  selector:'app-daily-confidence',imports:[DecimalPipe,EntryConfidenceComponent],
  template:`
    <details class="daily-analysis-section">
      <summary>Entry confidence · {{count}} scored / {{closed}} closed</summary>
      <p>Frozen at entry, not win probability. Points earned ÷ available points. Missing factors are excluded.
        Closed paper trades only · net after costs · swing exits shown separately from intraday totals.</p>
      <div class="daily-analysis-table"><table>
        <thead><tr><th>Market / strategy</th><th>Confidence</th><th>Trades</th><th>Wins / losses</th><th>Win rate</th><th>Net P&amp;L</th></tr></thead>
        <tbody>
          @for(r of rows;track $index){
            <tr><td>{{r.market}} · {{r.profile}}</td><td>{{r.band}}</td><td>{{r.closed}}</td>
              <td>{{r.wins}} / {{r.losses}}</td><td>{{100*r.wins/r.closed|number:'1.0-1'}}%</td>
              <td [class.good]="r.net>0" [class.bad]="r.net<0">₹{{r.net|number:'1.2-2'}}</td></tr>
          }@empty{<tr><td colspan="6">No closed trades for this session.</td></tr>}
        </tbody>
      </table></div>
      @for(t of swings;track t.tradeId){
        <div>Swing · {{t.symbol}} · ₹{{t.netRealisedPnl|number:'1.2-2'}} <app-entry-confidence [value]="t.entryConfidence" [expandable]="true" /></div>
      }
    </details>
  `
})
export class DailyConfidenceComponent {
  rows:ReturnType<typeof confidenceRows>=[];
  count=0;
  closed=0;
  swings:SwingConfidence[]=[];
  @Input({required:true}) set report(report:{trades:ConfidenceResult[];swingConfidence?:SwingConfidence[]}){
    this.swings=report.swingConfidence??[];
    const closed=[...report.trades,...this.swings].filter(t=>t.closedAtUtc);
    this.closed=closed.length;
    this.count=closed.filter(t=>t.entryConfidence).length;
    const swingRows=confidenceRows(this.swings).map(row=>row.profile==='Unscored'
      ? {...row,profile:'Swing · unscored'} : row);
    this.rows=[...confidenceRows(report.trades),...swingRows];
  }
}
