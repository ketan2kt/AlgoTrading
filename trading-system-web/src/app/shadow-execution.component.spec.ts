import { TestBed } from '@angular/core/testing';
import { ShadowExecutionComponent } from './shadow-execution.component';

describe('Shadow execution', () => {
  it('keeps unavailable routes out of the under-two-second count and separates savings from cost', () => {
    const view = TestBed.createComponent(ShadowExecutionComponent);
    const row = {strategy:'Intraday', market:'NIFTY', symbol:'NIFTY26DEC25000CE', sourceId:'demo',
      quantity:300, decisionAtUtc:'2026-12-29T05:00:00Z', paperPrice:100, paperMs:400,
      routeStatus:'OK', routeMs:98, bookStatus:'OK', available:300};
    view.componentRef.setInput('rows', [
      {...row,broker:'Groww',readyMs:1999,ask:101,estimatedSlippage:300},
      {...row,broker:'Upstox',readyMs:2000,ask:99,estimatedSlippage:-300},
      {...row,sourceId:'second',broker:'Upstox',symbol:'SENSEX26DEC84000PE',
        readyMs:null,estimatedSlippage:null,routeMs:null,routeStatus:'Timed out',bookStatus:'No fresh book'}
    ]);
    view.detectChanges();
    expect(view.componentInstance.counts()).toEqual({fast:1,slow:1,missing:1});
    const content = view.nativeElement.textContent;
    for (const text of ['10:30:00.000','Groww','Upstox','+₹300.00','-₹300.00','Timed out','No fresh book','not fills'])
      expect(content).toContain(text);
  });
});
