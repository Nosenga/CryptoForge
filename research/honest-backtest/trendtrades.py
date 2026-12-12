import pandas as pd, numpy as np
from replay import resample, FEE
SPLIT="2024-07-15"; A="2019-03-01"; Z="2026-12-01"
for sym in ["BTCUSDT","ETHUSDT"]:
    d=resample(pd.read_pickle(f"{sym}_1m.pkl"),"1D"); sma=d.c.rolling(50).mean(); sig=(d.c>sma)
    for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
        x=d.loc[a:z]; s=sig.loc[a:z]; rets=[]; inpos=False
        for i in range(len(x)-1):
            if not inpos and s.iloc[i]: e=x.o.iloc[i+1]*(1+0.0002); inpos=True
            elif inpos and not s.iloc[i]: rets.append(x.o.iloc[i+1]*(1-0.0002)*(1-FEE)/(e*(1+FEE))-1); inpos=False
        if inpos: rets.append(x.c.iloc[-1]*(1-FEE)/(e*(1+FEE))-1)
        r=np.array(rets)*100
        print(sym,lab,"n",len(r),"win%",round((r>0).mean()*100,1),"avg%",round(r.mean(),2),"median%",round(np.median(r),2),"t",round(r.mean()/(r.std(ddof=1)/np.sqrt(len(r))),2))
