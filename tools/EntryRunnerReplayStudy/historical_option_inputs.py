"""Validated read-only historical market-data inputs, never trading instructions.

The Groww historical exporter supplies Indian local naive timestamps. We attach
IST explicitly, retain raw hashes, and never invent missing prices, volume or OI.
"""
import datetime as dt
import hashlib
import json
from pathlib import Path
import re
from decimal import Decimal,ROUND_HALF_UP
import numpy as np

INDIA=dt.timezone(dt.timedelta(hours=5,minutes=30))
MARKETS=('nifty','bank-nifty','sensex')
FEE_SCHEDULE='GROWW-OPTIONS-2026-04-01-current-tariff-research'


class AmbiguousHistoricalMinute(ValueError):pass


def option_costs(transactions,exchange='NSE'):
    """Current application tariff, uniformly applied for research, not old notes.

    Transactions are (is_buy, actual modeled fill price, reference units).
    Rounding matches PaperTradingCostModel's positive AwayFromZero rounding.
    """
    if exchange not in ('NSE','BSE'):raise ValueError('Unknown fee venue')
    values=[(buy,Decimal(str(price)),Decimal(str(units))) for buy,price,units in transactions]
    if any(price<=0 or units<=0 for buy,price,units in values):raise ValueError('Invalid fee transaction')
    buy=sum((price*units for is_buy,price,units in values if is_buy),Decimal(0))
    sell=sum((price*units for is_buy,price,units in values if not is_buy),Decimal(0))
    turnover=buy+sell;brokerage=Decimal(20)*len(values)
    exchange_fee=turnover*Decimal('.000325' if exchange=='BSE' else '.0003503')
    ipft=turnover*Decimal('.000005');sebi=turnover*Decimal('.000001')
    gst=(brokerage+exchange_fee+ipft+sebi)*Decimal('.18')
    total=brokerage+sell*Decimal('.0015')+exchange_fee+ipft+sebi+gst+buy*Decimal('.00003')
    return total.quantize(Decimal('.01'),rounding=ROUND_HALF_UP)


def timestamp(value):
    if isinstance(value,(int,float)) or isinstance(value,str) and value.isdigit():
        number=float(value)
        return number/1000 if number>1e11 else number
    at=dt.datetime.fromisoformat(str(value).replace('Z','+00:00'))
    if at.tzinfo is None:at=at.replace(tzinfo=INDIA)
    return at.timestamp()


def normalize(record,quarantine_conflicts=False):
    market=record['market'];day=record['date'];dt.date.fromisoformat(day)
    if market not in MARKETS:raise ValueError('Unknown historical market')
    parts=record['contract'].split('-')
    if len(parts)!=5 or parts[-1] not in ('CE','PE'):raise ValueError('Unrecognized dated contract')
    expected={'nifty':('NSE','NIFTY'),'bank-nifty':('NSE','BANKNIFTY'),'sensex':('BSE','SENSEX')}[market]
    if tuple(parts[:2])!=expected:raise ValueError('Contract belongs to another market or venue')
    strike=float(parts[-2]);expiry=dt.date.fromisoformat(record['expiry'])
    match=re.fullmatch(r'(\d{2})([A-Z][a-z]{2})(\d{2})',parts[2])
    months={name:i+1 for i,name in enumerate('Jan Feb Mar Apr May Jun Jul Aug Sep Oct Nov Dec'.split())}
    if match is None or match[2] not in months or dt.date(2000+int(match[3]),months[match[2]],int(match[1]))!=expiry:
        raise ValueError('Contract expiry differs from provider metadata')
    if strike<=0 or expiry<=dt.date.fromisoformat(day):raise ValueError('Invalid selected contract/expiry')
    bars={};excluded=0;unusable=0;conflicted=set()
    history=record['history']
    if 'candles' not in history:
        if history.get('typedParserRejected') and history.get('rawPayload',{}).get('candles')==[]:
            return None
        raise ValueError('Unrecognized historical provider response')
    for row in history['candles']:
        at=timestamp(row['sourceTimestamp']);local=dt.datetime.fromtimestamp(at,INDIA)
        if str(local.date())!=day:raise ValueError('Historical candle belongs to another date')
        minute=local.hour*60+local.minute
        if not 555<=minute<930:excluded+=1;continue
        prices=[float(row[k]) for k in ('open','high','low','close')]
        if any(v<=0 for v in prices):unusable+=1;continue
        op,high,low,close=prices
        if high<max(op,close) or low>min(op,close):raise ValueError('Inconsistent historical OHLC')
        def optional(name):
            value=row.get(name)
            if value is None:return float('nan')
            value=float(value)
            return value if value>=0 else float('nan')
        value=np.array([at,*prices,optional('volume'),optional('openInterest')])
        if at in conflicted:continue
        if at in bars and not np.array_equal(bars[at],value,equal_nan=True):
            if not quarantine_conflicts:raise AmbiguousHistoricalMinute('Conflicting duplicate option minute')
            conflicted.add(at);bars.pop(at);continue
        bars[at]=value
    return dict(market=market,date=day,right=parts[-1],strike=strike,expiry=expiry.isoformat(),
        contract=record['contract'],bars=np.array([bars[k] for k in sorted(bars)]).reshape((-1,7)),
        excludedOutOfSession=excluded,unusablePriceRows=unusable,
        conflictedMinutes=sorted(conflicted),
        clock='Provider Indian-local timestamps explicitly normalized to UTC; source files retained')


def read_samples(directories):
    series={};receipts=[];attempts={};unavailable=[]
    for directory in directories:
        for done in sorted(directory.glob('attempt-*.done')):
            match=re.fullmatch(r'attempt-(\d{4})\.done',done.name)
            if match is None:raise ValueError('Unexpected attempt marker')
            number=match.group(1)
            path=directory/f'result-{number}.json'
            if not path.exists():path=directory/f'result-{number}.json.partial'
            attempts[(directory.name,number)]=dict(exitCode=done.read_text().strip(),hasOutput=path.exists())
            if not path.exists():continue
            raw=path.read_bytes();receipts.append(dict(path=str(path),sha256=hashlib.sha256(raw).hexdigest()))
            response=json.loads(raw)
            for record in response['results']:
                item=normalize(record,quarantine_conflicts=True)
                if item is None:
                    unavailable.append(dict(market=record['market'],date=record['date'],contract=record['contract'],reason='Provider returned no candles'))
                    continue
                if item['conflictedMinutes']:
                    unavailable.append(dict(market=record['market'],date=record['date'],contract=record['contract'],
                        reason='Conflicting minutes quarantined; remaining observations retained; no revision chosen',
                        minutes=item['conflictedMinutes']))
                key=(item['market'],item['date'],item['right'])
                if key in series:
                    old=series[key]
                    if old['contract']!=item['contract'] or not np.array_equal(old['bars'],item['bars'],equal_nan=True):
                        raise ValueError('Conflicting historical source revisions; no silent latest-price selection')
                series[key]=item
    pairs={}
    for (market,day,right),item in series.items():pairs.setdefault((market,day),{})[right]=item
    return pairs,dict(inputs=receipts,attempts=list(attempts.values()),unavailable=unavailable)


def load_index_sessions(roots,market):
    rows={};receipts=[]
    for root in roots:
        for path in sorted((root/market).glob('*.json')):
            if path.name.endswith('.receipt.json'):continue
            raw=path.read_bytes();digest=hashlib.sha256(raw).hexdigest()
            if digest.lower()!=json.loads(path.with_suffix('.receipt.json').read_text())['sha256'].lower():
                raise ValueError('Index source checksum mismatch')
            receipts.append(dict(path=str(path),sha256=digest))
            for row in json.loads(raw)['data']['candles']:
                at=dt.datetime.fromisoformat(row[0]).astimezone(INDIA)
                if not 555<=at.hour*60+at.minute<930:continue
                key=at.timestamp();value=tuple(float(v) for v in row[1:5])
                if key in rows and rows[key]!=value:raise ValueError('Conflicting index source prices')
                rows[key]=value
    sessions={}
    for at,value in sorted(rows.items()):
        day=str(dt.datetime.fromtimestamp(at,INDIA).date())
        sessions.setdefault(day,[]).append([at,*value])
    return {d:np.asarray(v) for d,v in sessions.items()},receipts


def read_causal_feature_cache(cache,producer_source,feature_manifest):
    """Verify an immutable producer artifact without executing its research code.

    Read ONLY event clocks, directions and causal feature columns. Outcome labels
    in the numerical archive are deliberately not returned as predictors.
    """
    manifest=json.loads(cache.with_suffix('.manifest.json').read_text())
    if hashlib.sha256(cache.read_bytes()).hexdigest()!=manifest['cacheSha256']:
        raise ValueError('Causal feature cache checksum differs')
    if hashlib.sha256(producer_source.read_bytes()).hexdigest()!=manifest['sourceSha256']:
        raise ValueError('Frozen causal feature producer differs')
    metadata=json.loads(feature_manifest.read_text())
    if metadata['sourceSha256']!=manifest['sourceSha256']:
        raise ValueError('Feature column manifest belongs to another producer')
    names=metadata['featureNames']
    if any(any(word in name.lower() for word in ('grosspnl','netpnl','grossr','future','outcome')) for name in names):
        raise ValueError('An outcome column cannot be a causal feature')
    data={}
    with np.load(cache,allow_pickle=False) as saved:
        for market in MARKETS:
            x=saved[market+'__x'];day=saved[market+'__day'];at=saved[market+'__at']
            if len(names)!=x.shape[1] or len(x)!=len(day) or len(x)!=len(at) or not np.isfinite(x).all():
                raise ValueError('Malformed causal feature matrix')
            data[market]=dict(x=x,day=day,at=at)
    return data,names,dict(cacheSha256=manifest['cacheSha256'],producerSha256=manifest['sourceSha256'],inputs=manifest['inputs'])
