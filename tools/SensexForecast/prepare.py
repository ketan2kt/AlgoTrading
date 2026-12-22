import sys
import duckdb
db=duckdb.connect(config={'threads':4,'memory_limit':'2300MB'})
p=sys.argv[1].replace("'", "''") + '/'
db.execute("set enable_progress_bar=false")
def run(s):return db.execute(s)
def show(s): print(run(s).fetchall(),flush=True)
run(f"""create view calendar as select distinct day as dt,
  epoch(day::date + time '03:45:00')::bigint as d
  from '{p}bars/sensex.parquet' where day >= date '2024-01-01' and day < date '{sys.argv[2]}'""")
run(f"create view q as select * from '{p}sensex-contracts.parquet'")
show("select year(dt),count(*),max(dt) from calendar group by all")
run("create table nearest as select day0,min(dte) as dte from q where dte>0 group by all")
run("create table chain as select day0 as d,k,w,dte,r,o,h,l,c,v,oi,src from q join nearest using(day0,dte) where day0 in (select d from calendar) and r>=0 and r<375 and l>0 and o>=l and o<=h and c>=l and c<=h qualify row_number() over(partition by day0,k,w,r order by src)=1")
run("copy (select dt,d,count(distinct r) bars,min(dte) dte from calendar left join chain using(d) group by all order by d) to 'days.csv' (header true)")
run("copy (select d,k,w,dte,r,o,h,l,c,v,coalesce(oi,0) oi,src from chain order by d,k,w,r) to 'opt.csv' (header false)")
for a in ['sensex','nifty']:
 run(f"""copy (select d,(ts-d)//60 r,o,h,l,c,coalesce(v,0) v from '{p}bars/{a}.parquet' join calendar on dt=day where ts>=d and ts<d+22500 order by ts) to '{a}.csv' (header false)""")
for a in ['icicibank','hdfcbank','sbin','reliance','axisbank','tcs','infy','bhartiartl','lt','kotakbank']:
 run(f"""copy (select d,(ts-d)//60 r,o,h,l,c,coalesce(v,0) v from '{p}../bars/{a}.parquet' join calendar on dt=day where ts>=d and ts<d+22500 order by ts) to '{a}.csv' (header false)""")
