import os
os.environ.update(OMP_NUM_THREADS='4',OPENBLAS_NUM_THREADS='1',MKL_NUM_THREADS='1')
import numpy as np,pandas as pd,duckdb
q=duckdb.connect(config={'threads':4,'memory_limit':'2400MB'})
p=pd.read_csv('oldpanel.csv').sort_values(['d','r','w']).merge(pd.read_csv('days.csv'),on='d',how='left').reset_index(drop=True)
print(len(p),flush=True)
q.execute("""create table opt as select column00 d,column04+1 r,column01 k,column02 w,column05 o,column06 h,column07 l,column08 c,column09 v,column10 oi from read_csv_auto('opt.csv',header=false)""")
q.execute("""create table stats as select *,lag(c,1) over a p1,lag(c,3) over a p3,lag(c,10) over a p10,
avg(v) over (a rows between 14 preceding and 1 preceding) av,
avg(h-l) over (a rows between 10 preceding and current row) ar,lag(oi,10) over a poi
from opt window a as(partition by d,k,w order by r)""")
numeric=p[['d','r','w','k']].copy()
x=q.sql("""select p.i, a.c,a.h,a.l,a.v,a.oi,a.p1,a.p3,a.p10,a.av,a.ar,a.poi,
b.c bc,b.v bv,b.oi boi,b.p1 bp1,b.p3 bp3,b.p10 bp10,b.av bav,b.poi bpoi,
lo.c lc,hi.c hc,alt.c alt,alt2.c alt2
from (select row_number() over()-1 i,* from numeric) p
join stats a using(d,r,k,w)
left join stats b on a.d=b.d and a.k=b.k and a.r=b.r and a.w=-b.w
left join opt lo on a.d=lo.d and a.k-100=lo.k and a.r=lo.r and a.w=lo.w
left join opt hi on a.d=hi.d and a.k+100=hi.k and a.r=hi.r and a.w=hi.w
left join opt alt on a.d=alt.d and a.k-100=alt.k and a.r=alt.r and a.w=-alt.w
left join opt alt2 on a.d=alt2.d and a.k+100=alt2.k and a.r=alt2.r and a.w=-alt2.w
order by i""").df()
q.close()
if not np.array_equal(x.i,np.arange(len(p))): raise ValueError("Misaligned panel")
print('options ready',flush=True)
def load(s):
 a=pd.read_csv(s+'.csv',header=None,names=['d','r','o','h','l','c','v'])
 a.index=a.d*1000+a.r
 return a[~a.index.duplicated(keep=False)]
idx=p.d*1000+p.r-1
def at(s):return s.reindex(idx).to_numpy()
def lag(s,n):return s.reindex(idx-n).to_numpy()
u=load("sensex")
C=at(u.c)
w=p.w.to_numpy()
n=load('nifty')
rng=at((u.h-u.l).rolling(14).mean()).clip(2)
f={'side':w,'minute':p.r,'tte':p.dte,'reg':p.regime,'eff':p.eff,'cashrange':rng,'premium':x.c,'cp':(x.h-x.l)/x.c,'loc':(x.c-x.l)/(x.h-x.l+.05),'optrange':x.ar/x.c,'ov':np.log1p(x.v),'oi':np.log1p(x.oi),'flow':x.v/(x.av+1),'oich':(x.oi-x.poi)/(x.poi+1),'mny':w*(C-p.k)/100,'skew':np.log((x.oi+1)/(x.boi+1)),'volskew':np.log((x.v+1)/(x.bv+1)),'xvol':x.bv/(x.bav+1),'xoi':(x.boi-x.bpoi)/(x.bpoi+1),'curve':(x.lc+x.hc-2*x.c)/rng,'resid':(x.lc+x.hc-2*x.c-x.alt-x.alt2+2*x.bc)/rng,'parity':(x.c-x.bc-w*(C-p.k))/rng,'straddle':(x.c+x.bc)/rng,'delta':(x.lc-x.hc)*w/200}
for i in [1,3,10]:
 pc=x['p'+str(i)];pb=x['bp'+str(i)]
 f[f'opt{i}']=(x.c-pc)/rng
 f[f'carry{i}']=(x.c-pc+x.bc-pb)/rng
 f[f'basis{i}']=(x.c-pc-x.bc+pb-w*(C-lag(u.c,i)))/rng
 f[f'drift{i}']=(x.c-pc-w*(C-lag(u.c,i))*np.clip(f['delta'],.2,.85))/rng
a=[load(t) for t in 'icicibank hdfcbank sbin reliance axisbank tcs infy bhartiartl lt kotakbank'.split()]
for i in [1,3,10,15]:
 move=w*(C-lag(u.c,i))/rng
 nm=w*C*(at(n.c)/lag(n.c,i)-1)/rng
 wm=np.array([(at(t.c)/lag(t.c,i)-1)*w*C/rng for t in a])
 f[f'cash{i}']=move; f[f'lead{i}']=nm-move
 f[f'pop{i}']=np.sign(wm).mean(axis=0); f[f'rot{i}']=wm.mean(axis=0)-move
 f[f'bank{i}']=wm[:3].mean(axis=0)-move;f[f'it{i}']=wm[[5,6]].mean(axis=0)-move
 f[f'disp{i}']=wm.std(axis=0)
 f[f'center{i}']=w*(C-at(u.c.rolling(i).mean()))/rng
 f[f'edge{i}']=w*(2*C-at(u.h.rolling(i).max())-at(u.l.rolling(i).min()))/rng
f['body']=w*(C-at(u.o))/rng
f['open']=w*(C-at(u.groupby('d').o.transform('first')))/rng
f['extreme']=w*(2*C-at(u.groupby('d').h.cummax())-at(u.groupby('d').l.cummin()))/rng
f['rangechange']=at((u.h-u.l).rolling(3).mean())/rng
f['impulse']=f['opt1']-f['cash1']*.5
f['term']=f['straddle']/np.sqrt(p.dte.clip(lower=1))
ft=pd.DataFrame(f).replace([np.inf,-np.inf],np.nan).astype('float32')
duckdb.sql("copy ft to 'features.parquet' (format parquet)")
print(ft.shape,ft.isna().mean().sort_values().tail(),flush=True)
