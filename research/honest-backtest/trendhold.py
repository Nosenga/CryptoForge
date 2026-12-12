import pandas as pd, numpy as np
from replay import resample, FEE
SPLIT="2024-07-15"; A="2019-03-01"; Z="2026-12-01"
for sym in ["BTCUSDT","ETHUSDT"]:
    m1=pd.read_pickle(f"{sym}_1m.pkl"); d=resample(m1,"1D")
    for n in [50,100,200]:
        sma=d.c.rolling(n).mean(); want=(d.c>sma).shift(1).fillna(False)  # decide at close, act next open
        r=d.o.shift(-1)/d.o-1  # open-to-open return held from today's open
        for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
            w=want.loc[a:z]; rr=r.loc[a:z].fillna(0)
            trades=w.astype(int).diff().abs().fillna(w.iloc[0]).values
            eq=np.cumprod((1+np.where(w,rr,0))*(1-(FEE+0.0002)*trades))
            dd=(eq/np.maximum.accumulate(eq)-1).min()*100
            bh=np.cumprod(1+rr); bhdd=(bh/np.maximum.accumulate(bh)-1).min()*100
            print(sym,n,lab,f"trend {(eq[-1]-1)*100:7.1f}% dd {dd:6.1f}% | buy&hold {(bh.iloc[-1]-1)*100:7.1f}% dd {bhdd:6.1f}% | in-market {w.mean()*100:4.0f}% switches {int(trades.sum())}")
