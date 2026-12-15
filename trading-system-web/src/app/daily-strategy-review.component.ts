import { Component, Input } from '@angular/core';
import { DatePipe, DecimalPipe, PercentPipe } from '@angular/common';
import type { StrategyReview } from './paper-report.service';

@Component({
  selector: 'app-daily-strategy-review',
  standalone: true,
  imports: [DecimalPipe, DatePipe, PercentPipe],
  styles: [`
    :host { display:block; min-width:0; }
    details { border:1px solid #527b535e; border-radius:.45rem; padding:.45rem .65rem; margin-block:.4rem; }
    summary { cursor:pointer; font-size:.86rem; font-weight:650; }
    p, small { font-size:.79rem; margin:.45rem 0; }
    .scroll { overflow-x:auto; }
    table { width:100%; white-space:nowrap; border-collapse:collapse; font-size:.79rem; font-variant-numeric:tabular-nums; }
    th, td { text-align:right; padding:.32rem .45rem; border-bottom:1px solid #527b534d; }
    :is(th,td):first-child { text-align:left; white-space:normal; min-width:10rem; }
    th { background:#19543212; }
    .good { color:#075a31; } .bad { color:#9e1733; }
  `],
  template: `
    <details aria-label="Strategy and sizing review">
      <summary>Regular · {{review.regular.trades}} closed ·
        <strong [class.good]="review.regular.net>0" [class.bad]="review.regular.net<0">₹{{review.regular.net|number:'1.2-2'}}</strong>
        · Other ₹{{review.other.net|number:'1.2-2'}}
        @if (review.sizeMismatches) { <span class="bad"> · {{review.sizeMismatches}} size mismatches</span> }
        @if (review.unverifiedSizes) { · {{review.unverifiedSizes}} sizes unverified }
        @if (review.fullDespiteSuggestionCount) { · {{review.fullDespiteSuggestionCount}} full size despite smaller suggestion }
      </summary>
      <p>Closed paper results after charges. Other includes Hero Zero, expansion pairs, separate add-ons and research.
        Each table groups the same regular trades differently. Do not add tables together.</p>
      @if (review.exposureWarning) { <p role="status">{{review.exposureWarning}}</p> }
      @for (section of sections; track section.key) {
        @if (review[section.key].length) {
          <div class="scroll"><table [attr.aria-label]="section.label">
            <thead><tr><th>{{section.label}}</th><th>Trades</th><th>W / L</th><th>Gross ₹</th><th>Costs ₹</th><th>Net ₹</th><th>Worst ₹</th></tr></thead>
            <tbody>@for (b of review[section.key]; track b.name) {
              <tr><td>{{b.name}}</td><td>{{b.trades}}</td><td>{{b.wins}} / {{b.losses}}</td>
                <td>{{b.gross|number:'1.2-2'}}</td><td>{{b.costs|number:'1.2-2'}}</td>
                <td [class.good]="b.net>0" [class.bad]="b.net<0">{{b.net|number:'1.2-2'}}</td>
                <td>{{b.worstNet|number:'1.2-2'}}</td></tr>
            }</tbody>
          </table></div>
        }
      }

      @if (review.entries.length) {
        <p>Sequence uses the previous regular trade on this index today. Overlap means another index already held the same side (CE or PE).
          Suggested fraction is advisory, not the approved quantity. Compare approval with the initial paper fill, not the remaining units.</p>
        <div class="scroll"><table aria-label="Entry and sizing evidence">
          <thead><tr><th>Entry · IST</th><th>Sequence</th><th>Already open</th><th>Configured</th><th>Suggested</th><th>Approved</th><th>Filled</th><th>Planned loss ₹</th><th>Size check</th></tr></thead>
          <tbody>@for (e of review.entries; track e.tradeId) {
            <tr><td>{{e.at ? (e.at|date:'HH:mm:ss':'+0530') : '—'}} · {{e.symbol}}</td>
              <td>{{e.sequence}}</td><td>{{e.alreadyOpen == null ? 'Unverified' : e.alreadyOpen.join(', ') || 'None'}}</td>
              <td>{{e.configuredUnits ?? '—'}}</td><td>{{e.advisoryFraction == null ? '—' : (e.advisoryFraction|percent:'1.0-1')}}</td>
              <td>{{e.approvedUnits ?? '—'}}</td><td>{{e.filledUnits ?? '—'}}</td>
              <td>{{e.plannedRisk == null ? '—' : (e.plannedRisk|number:'1.2-2')}}</td>
              <td [class.bad]="e.sizeStatus==='Mismatch'">{{e.sizeStatus}}@if (e.fullSizeDespiteSuggestion) { · Full size }</td></tr>
          }</tbody>
        </table></div>
      } @else { <p>No regular entries recorded.</p> }
    </details>`
})
export class DailyStrategyReviewComponent {
  @Input({required:true}) review!: StrategyReview;
  readonly sections = [
    {key:'bySetup',label:'Index · setup · market condition at entry'},
    {key:'bySequence',label:'Entry sequence'},
    {key:'byExposure',label:'Same-side exposure'}
  ] as const;
}
