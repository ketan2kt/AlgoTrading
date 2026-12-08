import { HttpClient, HttpHeaders } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { HubConnection, HubConnectionBuilder, HubConnectionState } from '@microsoft/signalr';
import { Observable, Subject, switchMap, timeout } from 'rxjs';
import { TradingWorkspaceSnapshot } from './trading-workspace';
import { WorkspaceIndexQuote, WorkspaceValuationSnapshot } from './workspace-valuation';

@Injectable({ providedIn: 'root' })
export class TradingWorkspaceService {
  private static readonly markets = ['nifty', 'sensex', 'bank-nifty'];
  private readonly http = inject(HttpClient);
  private readonly updates = new Subject<TradingWorkspaceSnapshot>();
  private readonly valuations = new Subject<WorkspaceValuationSnapshot>();
  private readonly indexQuotes = new Subject<WorkspaceIndexQuote>();
  indexQuotes$():Observable<WorkspaceIndexQuote>{return this.indexQuotes.asObservable();}
  valuations$():Observable<WorkspaceValuationSnapshot>{return this.valuations.asObservable();}
  getValuation(market:string):Observable<WorkspaceValuationSnapshot>{
    return this.http.get<WorkspaceValuationSnapshot>(`/api/trading-workspace/${market}/valuation`).pipe(timeout(3500));
  }
  private connection: HubConnection | null = null;
  private connectionStart: Promise<void> | null = null;
  private groupsReady = false;
  private wanted = false;
  private retry:ReturnType<typeof setTimeout>|null=null;
  private retryConnect():void {
    if(!this.wanted || this.retry)return;
    this.retry=setTimeout(()=>{this.retry=null;if(this.wanted)void this.connect('').catch(()=>{});},2000);
  }

  getMarket(market: string, extendedHistory = false): Observable<TradingWorkspaceSnapshot> {
    return this.http.get<TradingWorkspaceSnapshot>(`/api/trading-workspace/${market}?candleCount=${extendedHistory ? 7000 : 750}`);
  }

  requestTradeExit(market: string, tradeId: string): Observable<{ status: string }> {
    return this.http.get<{ token: string }>('/api/security/antiforgery-token').pipe(
      switchMap(({ token }) => this.http.post<{ status: string }>(
        `/api/paper/trades/${encodeURIComponent(market)}/${encodeURIComponent(tradeId)}/exit`, {},
        { headers: new HttpHeaders({ 'X-CSRF-TOKEN': token }) })),
    );
  }

  updates$(): Observable<TradingWorkspaceSnapshot> {
    return this.updates.asObservable();
  }

  async connect(_market: string): Promise<void> {
    this.wanted=true;
    if (!this.connection) {
      this.connection = new HubConnectionBuilder()
        .withUrl('/hubs/system-health')
        .withAutomaticReconnect([0, 2000, 5000, 10000])
        .build();
      this.connection.on('marketWorkspaceUpdated', (updatedMarket, snapshot) => {
        this.updates.next({ ...(snapshot as TradingWorkspaceSnapshot), marketCode: updatedMarket });
      });
      this.connection.on('marketValuationUpdated', value => this.valuations.next(value as WorkspaceValuationSnapshot));
      this.connection.on('marketIndexQuoteUpdated', value => this.indexQuotes.next(value as WorkspaceIndexQuote));
      this.connection.onreconnecting(() => { this.groupsReady = false; });
      this.connection.onclose(() => { this.groupsReady = false; this.retryConnect(); });
      this.connection.onreconnected(() => this.connect(_market).catch(()=>{}));
    }
    const hub = this.connection;
    if (hub.state === HubConnectionState.Reconnecting || (hub.state === HubConnectionState.Connected && this.groupsReady)) return;
    if (this.connectionStart) return this.connectionStart;
    const join = async () => {
      if (hub.state === HubConnectionState.Disconnected) await hub.start();
      await Promise.all(TradingWorkspaceService.markets.map(code => hub.invoke('SubscribeMarketWorkspace', code)));
      if (this.connection === hub && hub.state === HubConnectionState.Connected) this.groupsReady = true;
    };
    this.connectionStart = join().catch(error=>{if(this.connection===hub)this.retryConnect();throw error;})
      .finally(() => { if (this.connection === hub) this.connectionStart = null; });
    return this.connectionStart;
  }

  async disconnect(): Promise<void> {
    this.wanted=false;
    if(this.retry)clearTimeout(this.retry);
    this.retry=null;
    const hub=this.connection;
    this.connection = null;
    this.connectionStart = null;
    this.groupsReady = false;
    if(hub)await hub.stop();
  }
}
