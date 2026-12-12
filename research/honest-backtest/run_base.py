import pandas as pd, numpy as np, pickle, sys
from replay import *
SPLIT="2024-07-15"; A="2019-03-01"; Z="2026-12-01"
res=[]
for sym in ["BTCUSDT","ETHUSDT"]:
    m1=pd.read_pickle(f"{sym}_1m.pkl"); m15=build(m1); m15.to_pickle(f"{sym}_15m.pkl")
    sig=signals(m15)
    for name,cfg in STRATS.items():
        b,s=sig[name]
        for slip in [0.0002,0.0005]:
            for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
                tr=simulate(m1,m15,b,s,cfg["sl"],cfg["tp"],micro=name=="MicroTarget",slip=slip,start=a,end=z)
                st=stats(tr,cfg["sl"]); st.update(sym=sym,strat=name,slip=slip,split=lab,
                    why=pd.Series([t["why"] for t in tr]).value_counts().to_dict() if tr else {})
                res.append(st); print({k:(round(v,2) if isinstance(v,float) else v) for k,v in st.items()},flush=True)
    for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
        print(sym,lab,"buy&hold %",round(buy_hold(m1,a,z),1))
pickle.dump(res,open("base.pkl","wb"))
