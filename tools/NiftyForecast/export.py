"""Build the frozen Nifty model from the precomputed local study; never runs in the website."""
from pathlib import Path
import sys, json
import numpy as np
import pandas as pd
import duckdb
from sklearn.ensemble import ExtraTreesRegressor, HistGradientBoostingRegressor
from threadpoolctl import threadpool_limits

threadpool_limits(limits=1)
root = Path(sys.argv[1]).resolve()
F = root / 'vwap-forecast-20261219'
D = root / 'pattern-314a9015'
W = root / 'new-entries-b6772373'
M = root / 'magnitude-5d4b2caf'
B = root / 'breadth-1e702535'
cal = pd.read_csv(F / 'calendar.csv', names=['date','d'])
days = cal.d.values
dates = cal.set_index('d').date.to_dict()
run = duckdb.connect(config={'threads':2}).execute
run('set enable_progress_bar=false')
m = 'nifty'
models = {}
def read(where, name):
 return run(f"from '{where.as_posix()}/nifty-{name}.parquet'").df()

def hist(name, X, y, tr, hold, **params):
 clf=HistGradientBoostingRegressor(early_stopping=False,random_state=42,**params)
 clf.fit(X[tr],y[tr])
 trees=[]
 for tree, in clf._predictors:
  trees.append([[int(n['feature_idx']),float(n['num_threshold']),int(n['left']),int(n['right']),int(n['missing_go_to_left']),float(n['value'])] for n in tree.nodes])
 models[name]=dict(Features=X.columns.tolist(),Bias=float(clf._baseline_prediction.item()),Trees=trees)
 print(name,len(X[tr]),len(X[hold]),flush=True)
 return clf

grid=pd.read_csv(M/'nifty-grid.csv.gz')
X=read(M,'inputs')
month=grid.d.map(dates).str[:7]
tr=(month<'2026-07')&(grid.r%5==0)
hold=month>='2026-07'
x=X.drop(columns=['hurdle','premium','ivTime','stradVol','ivShift','turnover','skew','rangeRoom'])
clf=hist('Travel',x,np.log1p(grid.travel),tr,hold,max_iter=50,learning_rate=.08,max_leaf_nodes=9,min_samples_leaf=85,l2_regularization=10)
cut=np.quantile(np.expm1(clf.predict(x[tr])),2/3)
models['Cut']=float(np.log1p(cut))
a=pd.read_csv(root/'attribution-ef6fe618/nifty-forecast.csv.gz')
aft=a[a.date>='2026-07']
assert np.allclose(aft.large,cut)
assert np.allclose(aft.distance,np.expm1(clf.predict(x.iloc[aft.id])))
assert set(aft.id)==set(grid[hold].index[clf.predict(x[hold])>=models['Cut']])
params=dict(max_iter=48,learning_rate=.08,max_leaf_nodes=8,min_samples_leaf=100,l2_regularization=15)
g=read(B,'stockpred')
pos=read(B,'oi')
y=(g.ce-g.pe)*.5
mn=g.d.map(dates).str[:7]
tr=(mn<'2026-07')&(g.r%5==0)&np.isfinite(y)&g.ready&pos.ok
test=(mn>='2026-07')&g.signal&pos.ok
# oiPure uses inventory features only. Adding price or flow trains a different model.
cols=pos[['newc','newp','ratio','change','act','dte','center','putCall','wall','callBuild','putBuild','wings','n','fresh']]
oi=hist('Interest',cols,y.clip(-25000,25000),tr,test,**params)
direction=g.tilt.copy()
direction.loc[test]=oi.predict(cols[test])
sig=pd.read_csv(root/'oi-exits-8057cfb1/nifty-signals.csv')
subset=g[(mn>='2026-07')&g.signal].copy()
subset['key']=np.sign(direction.loc[subset.index])*subset.k
comp=subset.merge(sig,on=['d','r'],suffixes=('','_then'))
print('OI directions compared',len(comp),'mismatched',(comp.key!=comp.key_then).sum(),flush=True)
assert len(comp)==len(subset) and (comp.key==comp.key_then).all()
def spot(m):
 p=pd.read_csv(F/(m+'.csv'),names=['d','t','o','h','l','c','v']).sort_values(['d','t'])
 return p.set_index(['d','t']).reindex(pd.MultiIndex.from_product([days,range(375)]))
def bars(m):
 z=spot(m).to_numpy().reshape(-1,375,5)
 assert np.isfinite(z[:,:,:4]).all()
 return z
def past(a,n):
 return np.concatenate([np.repeat(a[:,0:1],n,axis=1),a[:,:-n]],axis=1)
def avg(a,k):
 b=np.cumsum(np.pad(a,((0,0),(1,0))),axis=1)
 return (b[:,1:]-b[:,np.maximum(0,np.arange(375)-k+1)])/np.minimum(k,np.arange(375)+1)[None,:]
def ext(a,k,high=True):
 return (np.maximum if high else np.minimum).reduce([a]+[past(a,t) for t in range(1,k)])

def info(m):
 a=bars(m)
 c=a[:,:,3]

 day,r=np.indices(c.shape)
 dt,t=np.where((r>=14)&(r<=342))
 z=pd.DataFrame(dict(d=days[dt],r=t+1,spot=c[dt,t]))
 f={}
 for s,k in [(m,''),('sensex' if m=='nifty' else 'nifty','peer')]:
  bars4=bars(s)
  o,h,l,b,v=np.moveaxis(bars4,2,0)
  v=pd.read_csv(D/(s+'-cash.csv'),header=None).values[:,6].reshape(b.shape)
  scale=np.maximum(avg(h-l,15),.05)
  ch=b-past(b,1)
  def put(n,x):f[k+n]=x[dt,t]
  put('gap',(o[:,0:1]-np.r_[o[0,0],b[:-1,-1]][:,None])/scale)
  put('day',(b-o[:,0:1])/scale)
  put('position',(2*b-np.maximum.accumulate(h,axis=1)-np.minimum.accumulate(l,axis=1))/scale)
  put('pos',(2*b-h-l)/np.maximum(h-l,.05))
  put('size',(h-l)/scale)
  put('vol',scale/b*10000)
  put('freq',avg(np.sign(ch),5))
  put('churn',avg((ch*past(ch,1)<0).astype(float),15))
  use=(v>0)&(avg((v>0).astype(float),15)>=.66)
  put('volume',np.where(use,v/np.maximum(1,avg(v,15)),np.nan))
  put('rotation',np.where(use,avg(v*np.sign(ch),5)/np.maximum(1,avg(v,5)),np.nan))
  put('volImpulse',np.where(use,avg(v,3)/np.maximum(1,avg(v,15)),np.nan))
  put('vwap',np.where(use,(b-np.cumsum((h+l+b)*v/3,axis=1)/np.maximum(1,np.cumsum(v,axis=1)))/scale,np.nan))
  for n in [1,3,5,10,15,30,60]:
   disp=b-past(b,n)
   put('vel'+str(n),disp/scale)
   if n>1:put('eff'+str(n),disp/np.maximum(.05,n*avg(abs(ch),n)))
   if n in [5,15]:
    res=past(ext(h,n),1);sup=past(ext(l,n,False),1)
    put('sweep'+str(n),(np.maximum(h-res,0)-np.maximum(sup-l,0))/scale)
    put('width'+str(n),(res-sup)/scale)
    put('loc'+str(n),(2*b-res-sup)/scale)
  put('accel',(ch-past(ch,1))/scale)
 for k in ('vel1','vel3','vel5','vel15','day','pos','vol','loc15','sweep5'):
  f['lead'+k]=f['peer'+k]-f[k]
 f['clock']=t
 return z,pd.DataFrame(f)


a,g=info(m)
z=grid[grid.r<344].reset_index(drop=True)
g=pd.concat([g.add_prefix('trend_'),X[grid.r<344].reset_index(drop=True)[['premium','dte','ivTime','ivShift','turnover','skew','rangeRoom']]],axis=1)
g['distance']=(a.spot-z.k)/50
mn=z.d.map(dates).str[:7]
bias=(z.ce-z.pe)*.5
tr=(mn<'2026-07')&(z.r%5==0)&np.isfinite(bias)&z.ready
te=(mn>='2026-07')&z.ready
tilt=hist('Tilt',g,bias.clip(-25000,25000),tr,te,**params)
prior=pd.read_csv(M/'nifty-edge.csv.gz')
assert np.allclose(tilt.predict(g[te]),prior.tilt[te])

f=read(W,'panel')
X=run(f"from '{W.as_posix()}/{m}-premise.parquet'").df()
ef=run(f"from '{W.as_posix()}/{m}-outcomes.parquet'").df()
ef['bad']=ef.missed>0
z=ef.groupby(['id','side'])[['trade','diffnet','bad','missed']].mean().unstack()
z=z.dropna()
obs=z.index.values
ix=pd.to_datetime(f.d.map(dates)).dt.to_period('Q')
pairs=[]
for side in [1,-1]:
 single=z['trade'][side].values
 delta=z['diffnet'][side].values
 danger=z['bad'][side].values
 missed=z['missed'][side].values
 pairs.extend([single.clip(-35000,60000)/20000,delta.clip(-50000,75000)/20000,danger,missed.clip(0,50000)/15000,(single>10000)*1.,(delta>0)*1.,(delta>5000)&(danger==0)])
y=np.column_stack(pairs)

q=pd.Period('2026Q4')
train=(ix.values[obs]<q)&((f.r.values[obs]+f.d.values[obs]//86400)%3==0)
wd=f.d.iloc[obs[train]]
weight=1/np.sqrt(wd.map(wd.value_counts()).values)
x=X.fillna(-9999).values
mo=ExtraTreesRegressor(n_estimators=32,min_samples_leaf=27,max_features=14,max_depth=10,n_jobs=1,random_state=73)
mo.fit(x[obs[train]],y[train],sample_weight=weight)
test=(ix==q)&f.ready&f.off
assert np.allclose(mo.predict(x[test])[:,[0,7]],read(W,'opp').loc[test,['craw','praw']])
trees=[]
for estimator in mo.estimators_:
 t=estimator.tree_
 trees.append([[int(t.feature[i]),float(t.threshold[i]),int(t.children_left[i]),int(t.children_right[i]),0,float(t.value[i,0,0]),float(t.value[i,7,0])] for i in range(t.node_count)])
models['Score']=dict(Features=X.columns.tolist(),Bias=0,Trees=trees)
Path(sys.argv[2]).write_text(json.dumps(models,separators=(',',':'),allow_nan=False))
print("Verified and exported",len(trees),"trees for CE and PE")
