import pandas as pd, numpy as np, itertools, pickle
from replay import *
SPLIT="2024-07-15"; A="2019-03-01"; Z="2026-12-01"
def daily_filter(m1,m15,n=200):
    d=resample(m1,"1D"); d["sma"]=d.c.rolling(n).mean(); d["ok"]=d.c>d.sma
    s=d["ok"].copy(); s.index=s.index+pd.Timedelta("1D")  # known after day closes
    close15=m15.index+pd.Timedelta("15min")
    j=pd.merge_asof(pd.DataFrame({"t":close15}),s.rename("ok").reset_index(),on="t",direction="backward")
    return j.ok.fillna(False).values.astype(bool)
rows=[]
for sym in ["BTCUSDT","ETHUSDT"]:
    m1=pd.read_pickle(f"{sym}_1m.pkl"); m15=pd.read_pickle(f"{sym}_15m.pkl"); sig=signals(m15)  # run run_base.py first
    filt=daily_filter(m1,m15)
    for name,cfg in STRATS.items():
        b,s=sig[name]
        for trail,f,so,useSell in itertools.product([True,False],[False,True],[None,1.0],[True,False]):
            if not s.any() and not useSell: continue
            for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
                tr=simulate(m1,m15,b,s if useSell else np.zeros_like(s),cfg["sl"],cfg["tp"],micro=name=="MicroTarget",
                    trail=trail,scale_out=so,extra_filter=filt if f else None,start=a,end=z)
                st=stats(tr,cfg["sl"]); st.update(sym=sym,strat=name,trail=trail,d200=f,scale=so,sellexit=useSell,split=lab)
                rows.append(st)
        print(sym,name,flush=True)
pickle.dump(rows,open("var.pkl","wb"))
