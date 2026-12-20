"""Item P8 router replay (research only). Adds Market Desk filters on top of the bot's own
signals and scores each strategy with and without them, same fees/slippage/split as REPORT.md."""
import pandas as pd, numpy as np, pickle
from replay import *
SPLIT="2024-07-15"; A="2019-03-01"; Z="2026-12-01"
TREND={"MA Crossover","MACD","Confluence","Volume Breakout"}; RANGE={"RSI","Bollinger Reversion","MicroTarget"}
rows=[]
for sym in ["BTCUSDT","ETHUSDT"]:
    m1=pd.read_pickle(f"{sym}_1m.pkl"); m15=build(m1)
    d=resample(m1,"1D"); up=(d.c>d.c.rolling(50).mean())          # decided at daily close
    upd=up.copy(); upd.index=upd.index+pd.Timedelta("1D")          # known from next day
    close15=m15.index+pd.Timedelta("15min")
    dayup=pd.merge_asof(pd.DataFrame({"t":close15}),upd.rename("up").reset_index().rename(columns={upd.index.name or "index":"t2"}),
                        left_on="t",right_on="t2",direction="backward")["up"].fillna(False).values.astype(bool)
    atrp=(m15.h1ATR/m15.h1c); med=atrp.rolling(96*90,min_periods=96*20).median()
    calm=(atrp<=1.5*med).fillna(False).values.astype(bool)
    adx=m15.h1ADX.values; trending=adx>=25; ranging=adx<20
    sig=signals(m15)
    for name,cfg in STRATS.items():
        b,s=sig[name]
        fit=(trending if name in TREND else ranging)
        variants={"as is":None,"router (fit+daily up+calm)":fit&dayup&calm,"router no vol":fit&dayup,"daily up only":dayup}
        for vn,flt in variants.items():
            for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
                tr=simulate(m1,m15,b,s,cfg["sl"],cfg["tp"],micro=name=="MicroTarget",slip=0.0002,start=a,end=z,extra_filter=flt)
                st=stats(tr,cfg["sl"]); st.update(sym=sym,strat=name,variant=vn,split=lab)
                rows.append(st); print({k:(round(v,3) if isinstance(v,float) else v) for k,v in st.items() if k in("sym","strat","variant","split","n","win","avg","t","acct","dd")},flush=True)
    for lab,(a,z) in {"in":(A,SPLIT),"out":(SPLIT,Z)}.items():
        print(sym,lab,"buy&hold %",round(buy_hold(m1,a,z),1),flush=True)
pickle.dump(rows,open("router.pkl","wb"))
