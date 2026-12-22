import sys,os
os.environ.update(OMP_NUM_THREADS='4',OPENBLAS_NUM_THREADS='1',MKL_NUM_THREADS='1')
import numpy as np,pandas as pd,duckdb
p=pd.read_csv('oldpanel.csv').sort_values(['d','r','w']).merge(pd.read_csv('days.csv'),on='d',how='left').reset_index(drop=True);F=duckdb.sql("from 'features.parquet'").df()
y=np.minimum(p.n0,p.n1).values
from sklearn.ensemble import HistGradientBoostingRegressor as H
epochs=p.dt.str[:7].to_numpy()

import json
keys=['d','r','w','k']
labels=[y.clip(-12000,18000)]
o=pd.read_csv('oldorders.csv')
for j in [1,2]:
 g=p[keys].merge(o[o.kind==j],how='left')
 labels.append(np.nan_to_num(np.minimum(g.n0,g.n1).to_numpy(),nan=0).clip(-12000,16000))
A=F.to_numpy(dtype='float32')
from pathlib import Path
from datetime import date,timedelta
shipped=Path(sys.argv[1])
pack=json.loads(shipped.read_bytes())
start=sys.argv[2][:7]
cutoff=date.fromisoformat(start+'-01')
end=(cutoff+timedelta(days=184)).strftime('%Y-%m')
if list(F.columns)!=pack['columns'] or len(A)!=len(p) or not np.array_equal(F.side,p.w) or not np.array_equal(F.minute,p.r):
 raise ValueError("Wrong feature order or row alignment")
if p.duplicated(keys).any() or (epochs>=start).any() or p.d.nunique()<600 or set(p.w)!={-1,1} or min(p.w.value_counts())<10000:
 raise ValueError("Incomplete, duplicate or out-of-window samples")
recent=p.dt>=(cutoff-timedelta(days=21)).isoformat()
if not recent.any() or F.isna().mean().max()>.15 or F.loc[recent].isna().mean().max()>.30:
 raise ValueError("Stale or incomplete training coverage")
print('Training',len(p),'samples',p.d.nunique(),'sessions through',p.dt.max(),flush=True)
for j,target in enumerate(labels):
  train=epochs<start
  if max(b['end'] for b in pack['blocks'] if b['head']==j)!=int(start.replace('-','')) or not np.isfinite(target).all() or not np.any(target>0) or not np.any(target<0):
   raise ValueError("Invalid training window or labels")
  model=H(max_iter=75,learning_rate=.075,max_leaf_nodes=11,min_samples_leaf=max(100,train.sum()//500),l2_regularization=5.,early_stopping=False,random_state=8) if j==0 else H(max_iter=52,learning_rate=.09,max_leaf_nodes=12,min_samples_leaf=max(100,train.sum()//650),l2_regularization=5,early_stopping=False,random_state=12)
  model.fit(A[train],target[train])

  trees=[]
  for estimators in model._predictors:
   nodes=estimators[0].nodes
   trees.append([[int(r['feature_idx']),float(np.clip(r['num_threshold'],-1e100,1e100)),int(r['left']),int(r['right']),int(r['missing_go_to_left']),float(r['value'])] for r in nodes])
  pack['blocks'].append(dict(head=j,start=int(start.replace('-','')),end=int(end.replace('-','')),bias=float(model._baseline_prediction[0,0]),trees=trees))
  print(j,start,len(trees),flush=True)
  # Check the exported tree traversal (including missing features) against sklearn.
  check=A[::317]
  def predict(row):
   score=pack['blocks'][-1]['bias']
   for tree in trees:
    node=tree[0]
    while node[2]:
     v=float(row[node[0]])
     left=node[4] if np.isnan(v) else v<=node[1]
     node=tree[node[2] if left else node[3]]
    score+=node[5]
   return score
  np.testing.assert_allclose([predict(row) for row in check],model.predict(check),rtol=1e-9,atol=1e-7)
with open('candidate.json','w') as fw:
 json.dump(pack,fw,separators=(',',':'),allow_nan=False)
