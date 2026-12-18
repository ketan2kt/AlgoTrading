import {Component, computed, input, signal} from '@angular/core';
import {WorkspaceIndexQuote} from './workspace-valuation';

@Component({
  selector: 'app-futures-pressure',
  template: `
    @let flow = reading();
    @let book = bookReading();
    <button type="button" [attr.aria-expanded]="expanded()" title="Estimated market pressure · Show sample details"
      (click)="openFor.set(expanded() ? '' : context())" (blur)="openFor.set('')" (keydown.escape)="openFor.set('')">
      @if (book) {
        <span>Book</span>
        <span class="buy">Bid {{book.bidPercent}}%</span>
        <span class="meter" aria-hidden="true"><i [style.width.%]="book.bidPercent"></i></span>
        <span class="sell">Ask {{100-book.bidPercent}}%</span>
      } @else if (flow && flow.buyPercent !== null) {
        <span class="caption">{{flow.optionsConfirmed ? 'Opt. + stocks' : 'Fut.'}}</span>
        <span class="buy">{{flow.optionsConfirmed ? 'Bull' : 'Buy'}} {{flow.buyPercent}}%</span>
        <span class="meter" aria-hidden="true"><i [style.width.%]="flow.buyPercent"></i></span>
        <span class="sell">{{flow.optionsConfirmed ? 'Bear' : 'Sell'}} {{100-flow.buyPercent}}%</span>
        <span class="grade">{{flow.confidence}} conf.</span>
      } @else {
        <span>Flow · {{flow ? 'Sampling' : '—'}}</span>
      }
    </button>
    @if (expanded()) {
      <div class="explanation">
        <strong>{{book ? 'Order book · rolling' : flow?.optionsConfirmed ? 'Options + stocks · last closed' : 'Futures pressure ·'}} {{minutes()}}m</strong>
        @if (book) {
          <span>{{book.contract}} · {{book.provider}}</span>
          <span>Bid and ask pressure from changes in resting orders, not executed trades. Display only.</span>
          <span>{{book.changedSeconds}} seconds with changes · {{book.minimumCoverage}}% of seconds in the quietest minute.</span>
        } @else if (flow) {
          <span>{{flow.contract}} · {{flow.provider}}</span>
          @if (flow.optionsConfirmed) {
            <span>Three call/put pairs confirmed by heavyweight stocks. Put pressure is reversed.</span>
            <span>Last minute minimum per leg: {{flow.samples}} classified samples · {{flow.coveragePercent}}% coverage.</span>
          } @else {
            <span>{{flow.samples}} classified samples · {{flow.coveragePercent || '<1'}}% of observed volume</span>
          }
          <span>Confidence measures data quality, not the chance of a winning trade.</span>
        } @else {
          <span>Waiting for fresh trades and bid/ask data for this candle.</span>
        }
      </div>
    }
  `,
  styles: `
    :host {display:inline-flex;position:relative;pointer-events:auto;align-self:center}
    button {display:inline-flex;align-items:center;gap:5px;white-space:nowrap;min-height:20px;
      line-height:1.2;font-family:inherit;font-size:11px;font-weight:600;letter-spacing:0;
      font-variant-numeric:tabular-nums;background:transparent;border:0;color:var(--ui-ink);padding:2px 4px;
      border-radius:4px;box-shadow:none;cursor:pointer}
    button:hover,button:focus-visible,button[aria-expanded=true] {background:var(--ui-button)}
    .caption {font-weight:500}.buy {color:#03512e}.sell {color:#942035}
    .meter {width:44px;height:4px;border-radius:3px;background:#b62e48;overflow:hidden}
    i {display:block;height:100%;background:#12643d;border-right:1px solid var(--ui-chart);box-sizing:border-box}
    .grade {font-weight:500;border-left:1px solid var(--ui-edge);padding-left:6px}
    .explanation {position:absolute;right:0;top:calc(100% + 5px);padding:10px;display:grid;gap:5px;
      border-radius:6px;background:var(--ui-surface);border:1px solid var(--ui-edge);
      box-shadow:0 4px 12px #1232;width:min(252px, 75vw);color:var(--ui-ink);font-size:12px;line-height:1.35}
    @media(max-width:940px){:host{position:static}.explanation{left:0;right:auto}.meter,.caption{display:none}}
  `,
})
export class FuturesPressureComponent {
  readonly quote = input<WorkspaceIndexQuote | null>();
  readonly market = input.required<string>();
  readonly minutes = input.required<number>();
  readonly now = input.required<number>();
  protected readonly context = computed(() => this.market() + ':' + this.minutes());
  protected readonly openFor = signal('');
  protected readonly expanded = computed(() => this.context() === this.openFor());
  protected readonly bookReading = computed(() => {
    const quote = this.quote(), flow = this.reading(), minutes = this.minutes();
    if (quote?.market !== this.market() || ![1, 5, 15].includes(minutes) ||
        (flow && flow.buyPercent !== null && flow.confidence !== 'Low')) return null;
    const row = quote.bookPressure?.find(x => x.minutes === minutes);
    if (!row || (flow && !flow.optionsConfirmed && row.contract !== flow.contract)) return null;
    const age = Math.max(this.now(), Date.parse(quote.receivedAtUtc)) - Date.parse(row.asOfUtc);
    return age >= 0 && age <= 8000 && Number.isInteger(row.bidPercent) && row.bidPercent >= 0 &&
      row.bidPercent <= 100 && row.minimumCoverage >= 40 && row.minimumCoverage <= 100 &&
      row.changedSeconds >= 24 * minutes && row.changedSeconds <= 60 * minutes ? row : null;
  });
  protected readonly reading = computed(() => {
    const quote = this.quote();
    if (quote?.market !== this.market()) return null;
    const row = quote.futuresPressure?.find(x => x.minutes === this.minutes());
    if (!row) return null;
    const at = Date.parse(row.asOfUtc), start = Date.parse(row.openUtc);
    const now = Math.max(this.now(), Date.parse(quote.receivedAtUtc));
    const end = start + this.minutes()*60000;
    const valid = row.optionsConfirmed
      ? this.market() === 'sensex' && at < end && now >= end && row.confidence !== 'Low'
      : now < end;
    return at >= start && at <= now && now-at <= 8000 && valid &&
      (row.buyPercent === null || (Number.isInteger(row.buyPercent) && row.buyPercent >= 0 && row.buyPercent <= 100))
      ? row : null;
  });
}
