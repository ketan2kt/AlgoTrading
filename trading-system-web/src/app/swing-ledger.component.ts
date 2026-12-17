import {DatePipe, DecimalPipe} from '@angular/common';
import {Component, Input} from '@angular/core';
import {SwingPosition} from './swing-scanner.service';
import {EntryConfidenceComponent} from './entry-confidence';

@Component({
  selector: 'app-swing-ledger',
  imports: [DatePipe,DecimalPipe,EntryConfidenceComponent],
  styleUrl: './compact-trade-ledger.component.scss',
  styles: [`
    .tag{display:inline-block;padding:4px 7px;border-radius:4px;background:var(--ui-raised);font-weight:650}
    .open-position .tag{color:var(--ui-positive);border-left-color:var(--ui-positive)}
    .alert{max-width:280px;white-space:normal;overflow-wrap:anywhere}
    .ledger-scroll{border:1px solid var(--ui-edge);border-radius:7px}
    .session-heading{border:0;padding:8px 0}
    .meta{color:var(--ui-muted);font-size:11px}
    td small{display:block;margin-top:3px}
  `],
  template: `
    @if (positions.length) {
      <div class="session-heading">Paper ledger · Prices and P&amp;L in ₹ · Times in IST
        @if (!history) { · Net includes estimated exit costs }
      </div>
      <div class="ledger-scroll" tabindex="0" role="region" [attr.aria-label]="history?'Swing trade history':'Active swing trades'">
        <table>
          <thead><tr>
            <th>Status</th><th class="number">Paper net P&amp;L</th><th>Contract</th>
            <th class="number">Entry</th><th class="number">{{history?'Avg exit':'Now'}}</th>
            <th class="number">SL</th><th class="number">Tgt</th><th class="number">Qty</th>
            <th>Exp</th><th class="number">Gross</th><th class="number">Costs</th>
            <th class="number">Peak</th><th class="number" title="Maximum adverse loss">MAE</th>
            <th>In</th>@if(history){<th>Out</th>}<th>Live execution</th>
          </tr></thead>
          <tbody>
            @for(p of positions;track p.id){
              <tr [class.open-position]="!history">
                <td><span class="tag status" [class.bad]="p.status==='SwingStopLoss'" [class.good]="p.status==='SwingTarget'" [title]="p.status">{{status(p)}}</span></td>
                <td class="number net" [class.good]="p.netPnl>0" [class.bad]="p.netPnl<0">{{signed(p.netPnl,2)}}
                  @if(stale&&!history){<small class="meta">Last saved</small>}</td>
                <td><strong [title]="p.contract">{{contract(p)}}</strong> <app-entry-confidence [value]="p.entryConfidence" /></td>
                <td class="number">{{p.entry | number:'1.2-2'}}</td>
                <td class="number">{{(history ? (p.averageExit ?? p.current) : p.current) | number:'1.2-2'}}
                  @if(stale&&!history){<small class="meta">Last saved</small>}</td>
                <td class="number bad">{{p.stop | number:'1.2-2'}}</td>
                <td class="number good">{{p.target | number:'1.2-2'}}</td>
                <td class="number">{{p.quantity}}
                  @if(!history && p.remainingQuantity!=null && p.remainingQuantity!==p.quantity){<small>{{p.remainingQuantity}} left</small>}</td>
                <td>{{p.expiry ? (p.expiry + 'T00:00:00Z' | date:'dd MMM':'UTC') : '—'}}</td>
                <td class="number" [class.good]="p.netPnl+p.costs>0" [class.bad]="p.netPnl+p.costs<0">{{signed(p.netPnl+p.costs,0)}}</td>
                <td class="number">{{p.costs | number:'1.0-0'}}</td>
                <td class="number good">{{p.peak==null?'—':(p.peak | number:'1.0-0')}}</td>
                <td class="number bad">{{p.adverseLoss==null?'—':(p.adverseLoss | number:'1.0-0')}}</td>
                <td>{{p.entered | date:'dd MMM HH:mm:ss':'+0530'}}</td>
                @if(history){<td>{{p.exited | date:'dd MMM HH:mm:ss':'+0530'}}</td>}
                <td>{{p.liveBroker??'—'}} · {{p.liveStatus ? readable(p.liveStatus) : 'No live intent'}}
                  @if(p.liveError){<small class="alert bad">{{p.liveError}}</small>}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    } @else {
      <p>{{history?'No closed swing trades.':'No active swing trades.'}}</p>
    }
  `
})
export class SwingLedgerComponent {
  @Input({required:true}) positions:SwingPosition[]=[];
  @Input() history=false;
  @Input() stale=false;

  protected readable(value:string) {return value.replace(/([a-z])([A-Z])/g,'$1 $2');}
  protected status(p:SwingPosition) {
    return ({Active:'Open',SwingTarget:'Target',SwingStopLoss:'SL',SwingExpiryExit:'Expiry',
      SwingTimeExit:'Time exit'} as Record<string,string>)[p.status] ?? this.readable(p.status);
  }
  protected contract(p:SwingPosition) {
    const right=p.contract.match(/(CE|PE)$/i)?.[1];
    return right && p.strike ? p.strike+right : p.contract;
  }
  protected signed(value:number, digits:number) {
    return (value>0?'+':value<0?'−':'')+Math.abs(value).toLocaleString('en-IN',{minimumFractionDigits:digits,maximumFractionDigits:digits});
  }
}
