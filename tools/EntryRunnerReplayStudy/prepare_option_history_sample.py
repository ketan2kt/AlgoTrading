"""Create bounded calendar-only historical GET plans; never select by P&L.

References are from a strictly earlier session or an explicitly observed first
actionable signal close. No broker credentials,
execution settings or orders are handled by this local plan generator.
"""
import argparse
import datetime as dt
import json
from pathlib import Path
from historical_option_inputs import load_index_sessions as load_sessions,read_causal_feature_cache


def first_actionable_reference(bars,events):
    if not len(events):return None
    known=float(min(events));observed=bars[bars[:,0]+60==known]
    if len(observed)!=1:raise ValueError('Signal reference is not a known completed minute')
    return float(observed[0,4]),known


def run(roots,output,days=(5,20),reference='prior-close',cache=None,producer=None,columns=None,exclude=None,interleave=False,
        start='2022-01-01',end='2026-11-30'):
    import numpy as np
    if output.exists():raise FileExistsError('Use a fresh bounded plan directory')
    output.mkdir(parents=True)
    sessions={};receipts={}
    for market in ('nifty','bank-nifty','sensex'):
        sessions[market],receipts[market]=load_sessions(roots,market)
    core,core_receipt=None,None
    if reference=='first-actionable':
        if any(v is None for v in (cache,producer,columns)):raise ValueError('Explicit verified causal event inputs are required')
        core,_,core_receipt=read_causal_feature_cache(cache,producer,columns)
    if len(days)>4 or not days or any(not 1<=v<=28 for v in days):raise ValueError('At most four bounded calendar thresholds are permitted')
    exclusions=[exclude] if isinstance(exclude,Path) else exclude or []
    excluded={p['date'] for path in exclusions for p in json.loads(path.read_text())['plans']}
    common=set.intersection(*(set(d for d,b in rows.items() if len(b)==375 and np.all(np.diff(b[:,0])==60)) for rows in sessions.values()))
    dt.date.fromisoformat(start);dt.date.fromisoformat(end)
    if start>end or start<'2020-01-01' or end>'2026-11-30':raise ValueError('Use bounded completed historical dates')
    common={d for d in common if start<=d<=end}
    months=sorted({d[:7] for d in common})
    chosen=[]
    for month in months:
        for threshold in days:
            eligible=sorted(d for d in common if d not in excluded and d.startswith(month) and int(d[-2:])>=threshold)
            if eligible:chosen.append(eligible[0])
    chosen=sorted(set(chosen))
    if interleave:chosen.sort(key=lambda d:(d[5:7],int(d[-2:])>=20,d[:4]))
    if len(chosen)>120:raise ValueError('Calendar probe exceeds120 source dates')
    manifest=[]
    for number,day in enumerate(chosen,1):
        plans=[];references=[]
        for market,rows in sessions.items():
            previous=max(d for d in rows if d<day)
            bars=rows[previous]
            price=float(bars[-1,4]);known=bars[-1,0]+60;reference_session=previous
            if core is not None:
                key=int(day.replace('-',''));events=core[market]['at'][core[market]['day']==key]
                observed=first_actionable_reference(rows[day],events)
                if observed is not None:price,known=observed;reference_session=day
            plans.append(dict(market=market,date=day,referencePrice=price))
            references.append(dict(market=market,referenceSession=reference_session,mode=reference,
                referenceKnownAtUtc=dt.datetime.fromtimestamp(known,dt.timezone.utc).isoformat(),referencePrice=price))
        name=f'sample-plan-{number:04d}.json'
        (output/name).write_text(json.dumps(plans,indent=2))
        manifest.append(dict(file=name,date=day,references=references))
    (output/'manifest.json').write_text(json.dumps(dict(scope=f'Calendar thresholds{days}; reference{reference}; no outcome selection; interleavedYears={interleave}',
        dates=len(chosen),plannedMarkets=len(chosen)*3,maximumContracts=len(chosen)*6,
        inputs=receipts,causalInputs=core_receipt,plans=manifest),indent=2))
    print(f'Bounded calendar sample: {len(chosen)} dates, {len(chosen)*3} market plans, at most{len(chosen)*6} option contracts')


if __name__=='__main__':
    p=argparse.ArgumentParser();p.add_argument('--raw',action='append',type=Path,required=True);p.add_argument('--output',type=Path,required=True)
    p.add_argument('--day',action='append',type=int);p.add_argument('--reference',choices=['prior-close','first-actionable'],default='prior-close')
    p.add_argument('--cache',type=Path);p.add_argument('--producer',type=Path);p.add_argument('--columns',type=Path)
    p.add_argument('--exclude',action='append',type=Path);p.add_argument('--interleave-years',action='store_true')
    p.add_argument('--start',default='2022-01-01');p.add_argument('--end',default='2026-11-30')
    a=p.parse_args();run(a.raw,a.output,a.day or (5,20),a.reference,a.cache,a.producer,a.columns,a.exclude,a.interleave_years,a.start,a.end)
