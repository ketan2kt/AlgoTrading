import { DatePipe, DecimalPipe } from '@angular/common';
import { Component, computed, input } from '@angular/core';
import type { ShadowExecutionRow } from './paper-report.service';

@Component({
  selector: 'app-shadow-execution',
  imports: [DatePipe, DecimalPipe],
  template: `
    <details class="daily-analysis-section" aria-label="Shadow execution">
      <summary>Shadow execution · {{counts().fast}} under 2s ·
        <strong [class.bad]="counts().slow > 0">{{counts().slow}} slow</strong> ·
        {{counts().missing}} unavailable
      </summary>
      <p>Read-only checks, not fills. Ready = decision to a successful broker read and fresh offer for the full quantity.
        Estimated slippage is the difference from paper price for that quantity, before fees. + costs more; − costs less.</p>
      <div class="daily-analysis-table"><table>
        <thead><tr><th>Decision · IST</th><th>Contract</th><th>Broker</th><th>To paper</th>
          <th>Broker read</th><th>Ready</th><th>Offer × units</th><th>Est. slippage</th></tr></thead>
        <tbody>
          @for(r of rows();track r.sourceId + r.broker) {
            <tr>
              <td>{{r.decisionAtUtc | date:'HH:mm:ss.SSS':'+0530'}}<small>{{r.strategy}}</small></td>
              <td>{{r.symbol}}<small>₹{{r.paperPrice | number:'1.2-2'}} × {{r.quantity}}</small></td>
              <td>{{r.broker}}</td>
              <td>{{duration(r.paperMs)}}</td>
              <td>{{r.routeStatus === 'OK' ? duration(r.routeMs) : r.routeStatus}}</td>
              <td><strong [class.bad]="r.readyMs != null && r.readyMs >= 2000">{{duration(r.readyMs)}}</strong></td>
              <td>@if(r.ask != null){₹{{r.ask | number:'1.2-2'}} × {{r.available}}}
                @if(r.bookStatus !== 'OK'){<small>{{r.bookStatus}}</small>}</td>
              <td>@if(r.estimatedSlippage != null){
                <strong [class.bad]="r.estimatedSlippage > 0" [class.good]="r.estimatedSlippage < 0">{{money(r.estimatedSlippage)}}</strong>
              } @else { — }</td>
            </tr>
          } @empty { <tr><td colspan="8">No shadow observations for this session.</td></tr> }
        </tbody>
      </table></div>
    </details>
  `
})
export class ShadowExecutionComponent {
  readonly rows = input.required<ShadowExecutionRow[]>();
  readonly counts = computed(() => {
    const counts = {fast: 0, slow: 0, missing: 0};
    for (const row of this.rows()) {
      if (row.readyMs == null) counts.missing++;
      else if (row.readyMs < 2000) counts.fast++;
      else counts.slow++;
    }
    return counts;
  });
  private readonly currency = new Intl.NumberFormat('en-IN', {style:'currency', currency:'INR', signDisplay:'exceptZero'});
  protected money(amount:number) { return this.currency.format(amount); }
  protected duration(ms:number|null) { return ms == null ? '—' : ms + ' ms'; }
}
