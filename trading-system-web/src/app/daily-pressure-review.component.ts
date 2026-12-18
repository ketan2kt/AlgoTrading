import { DatePipe, DecimalPipe } from '@angular/common';
import { Component, input } from '@angular/core';
import type { PressureReview } from './paper-report.service';

@Component({
  selector: 'app-daily-pressure-review',
  imports: [DatePipe, DecimalPipe],
  styles: [`
    :host {display:block; padding:.4rem .7rem; font-size:.83rem}
    p {margin:.45rem 0; line-height:1.45}
    section {padding:.4rem 0; border-top:1px solid #46805e66}
    .scroll {overflow-x:auto}
    table {width:100%; border-collapse:collapse; font-variant-numeric:tabular-nums}
    td,th {white-space:nowrap; padding:.3rem .55rem; text-align:right; border-bottom:1px solid #46805e40}
    td:first-child,th:first-child {text-align:left}
    .up {color:#075c35} .down {color:#a11731}
    summary {cursor:pointer; font-weight:600; padding:.3rem 0}
  `],
  template: `
    <p>Regular closed paper trades · early entry net is included in actual net. A deferred signal is not a booked saving.</p>
    <div class="scroll"><table><thead><tr>
      <th>Index</th><th>Early entries</th><th>Early entry net</th><th>Breaks deferred</th><th>Actual net</th><th>Drawdown</th>
    </tr></thead><tbody>
      @for (r of rows(); track r.market) {
        <tr><td>{{label(r.market)}}</td><td>{{r.earlyEntries ?? 0}}</td>
          <td>{{r.earlyEntries ? '₹' + (r.earlyEntryNet|number:'1.2-2') : '—'}}</td>
          <td>{{r.deferredBreaks ?? 0}}</td><td>₹{{r.actualNet|number:'1.2-2'}}</td><td>₹{{r.actualDrawdown|number:'1.2-2'}}</td></tr>
      }
    </tbody></table></div>
    <details><summary>Coverage and hypothetical skips</summary>
    <p>“Skip” removes only flagged trades that were actually taken. Other trades stay unchanged. No replacement trades assumed.</p>
    <div class="scroll"><table><thead><tr>
      <th>Index</th><th>Rated scans</th><th>Rated trades</th><th>Actual net</th><th>Skip net</th><th>Difference</th>
      <th>Losses avoided</th><th>Winners missed</th><th>Drawdown · actual → skip</th>
    </tr></thead><tbody>
    @for (r of rows(); track r.market) {
      <tr><td>{{label(r.market)}}</td><td>{{r.ratedScans}} / {{r.scans}}</td><td>{{r.ratedTrades}} / {{r.closedTrades}}</td>
        <td>₹{{r.actualNet|number:'1.2-2'}}</td>
        @if (r.omissionNet != null) {
          <td>₹{{r.omissionNet|number:'1.2-2'}}</td>
          <td [class.up]="r.omissionNet>r.actualNet" [class.down]="r.omissionNet<r.actualNet">₹{{r.omissionNet-r.actualNet|number:'1.2-2'}}</td>
          <td>₹{{r.avoidedLosses|number:'1.2-2'}}</td><td>₹{{r.missedProfits|number:'1.2-2'}}</td>
          <td>₹{{r.actualDrawdown|number:'1.2-2'}} → ₹{{r.omissionDrawdown|number:'1.2-2'}}</td>
        } @else { <td colspan="5">No rated closed trades</td> }
      </tr>
    }
    </tbody></table></div>
    </details>
    <p>Early turns · one lot, same option. First full minute after signal vs one minute later, both marked five minutes from first sample. Estimates use last prices less modeled charges, not fills or strategy exits. Overlaps are possible replacements, never added to P&amp;L. Times IST.</p>
    @for (r of rows(); track r.market) {
      <section><details>
        <summary>{{label(r.market)}} · {{r.turns.length}} early turns · {{r.backupScans}} Groww scans</summary>
        @if (r.feedChecks && r.upstoxReady != null && r.growwReady != null && r.growwRescues != null) {
          @let qualified = r.upstoxReady + r.growwRescues + (r.optionRescues ?? 0);
          <p>Qualified pressure: {{qualified}} / {{r.feedChecks}} scans
            ({{qualified / r.feedChecks * 100 | number:'1.0-1'}}%) ·
            Futures: Upstox {{r.upstoxReady}} · Groww {{r.growwReady}} · Groww alone {{r.growwRescues}} ·
            @if (r.market === 'sensex' && r.optionRescues != null) {
              Options + stocks {{r.optionRescues}} · No qualifying source {{r.feedChecks - qualified}}
            } @else { Neither {{r.feedChecks - qualified}} }</p>
        }
        @if (r.feedOnlyChecks && r.feedOnlyReady != null) {
          <p>Feed ready without an on-time entry scan: {{r.feedOnlyReady}} / {{r.feedOnlyChecks}} minutes ·
            includes open positions; excluded from entry counts.</p>
        }
        @if (r.bookChecks && r.bookScans != null) {
          <p>Five-minute order book: {{r.bookScans}} / {{r.bookChecks}} on-time scans ·
            resting orders only, not counted as qualified trade pressure.</p>
        }
        @if (r.feedDetails?.length) {
          <details>
            <summary>Pressure data by feed · {{r.lateScans ?? '—'}} late decisions</summary>
            <p>Futures feeds overlap. Options are checked only when neither future qualifies. Late decisions can miss a ready reading.</p>
            @for (d of r.feedDetails; track d.provider + d.state) {
              <div>{{d.provider}} · {{reason(d.state)}}: {{d.count}}
                @if (d.lastDetail) {
                  · Latest: {{d.lastDetail}}
                  @if (d.lastBlockedMinuteEndUtc) { · Minute ending {{d.lastBlockedMinuteEndUtc|date:'HH:mm':'+0530'}} IST }
                }
              </div>
            }
          </details>
        }
        @for (e of r.entries; track e.tradeId) {
          <p>{{e.atUtc|date:'HH:mm:ss':'+0530'}} · {{e.symbol}} · {{e.action === 'Wait' ? 'Would skip' : e.action}} · {{reason(e.reason)}} · ₹{{e.net|number:'1.2-2'}}</p>
        }
        @for (t of r.turns; track t.atUtc) {
          <p>{{t.atUtc|date:'HH:mm:ss':'+0530'}} · {{t.symbol || t.side}} ·
            @if (t.earlierNet != null && t.laterNet != null) {
              {{t.units}} units · {{t.earlierAtUtc|date:'HH:mm:ss':'+0530'}} ₹{{t.earlierNet|number:'1.2-2'}} vs
              {{t.laterAtUtc|date:'HH:mm:ss':'+0530'}} ₹{{t.laterNet|number:'1.2-2'}} ·
              <strong [class.up]="t.earlierNet>t.laterNet" [class.down]="t.earlierNet<t.laterNet">Δ ₹{{t.earlierNet-t.laterNet|number:'1.2-2'}}</strong>
              · marked {{t.endAtUtc|date:'HH:mm:ss':'+0530'}}
              @if (t.overlapSymbol) { · overlaps {{t.overlapSymbol}} @if (t.overlapNet != null) { (₹{{t.overlapNet|number:'1.2-2'}}) } }
            } @else { {{t.status}} }
          </p>
        }
        @if (!r.entries.length && !r.turns.length) { <p>No comparable decisions.</p> }
      </details></section>
    }
  `
})
export class DailyPressureReviewComponent {
  readonly rows = input.required<PressureReview[]>();
  protected label(code: string) { return code === 'nifty' ? 'Nifty' : 'Sensex'; }
  protected reason(code: string) { return code.replace(/([a-z])([A-Z])/g, '$1 $2'); }
}
