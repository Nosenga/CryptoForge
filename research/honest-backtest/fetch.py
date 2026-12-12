"""Download free Binance spot 1m klines (data.binance.vision) and build <SYMBOL>_1m.pkl.
Run from this folder:  python fetch.py   (needs pandas, numpy). ~400 MB of zips."""
import os, urllib.request, zipfile, glob, pandas as pd, numpy as np
BASE = "https://data.binance.vision/data/spot/monthly/klines"
os.makedirs("data", exist_ok=True)
for s in ["BTCUSDT", "ETHUSDT"]:
    for y in range(2019, 2027):
        for m in range(1, 13):
            f = f"data/{s}-1m-{y}-{m:02d}.zip"
            if os.path.exists(f): continue
            try: urllib.request.urlretrieve(f"{BASE}/{s}/1m/{os.path.basename(f)}", f)
            except Exception: pass  # month not published yet
    parts = []
    for f in sorted(glob.glob(f"data/{s}-1m-*.zip")):
        with zipfile.ZipFile(f) as z:
            d = pd.read_csv(z.open(z.namelist()[0]), header=None, usecols=[0, 1, 2, 3, 4, 5])
        if not str(d.iloc[0, 0]).isdigit(): d = d.iloc[1:]
        d = d.astype(float); t = d[0].values
        d[0] = pd.to_datetime(np.where(t > 1e14, t / 1000, t), unit="ms")  # 2025+ files use microseconds
        parts.append(d)
    df = pd.concat(parts); df.columns = ["t", "o", "h", "l", "c", "v"]
    df.drop_duplicates("t").set_index("t").sort_index().to_pickle(f"{s}_1m.pkl")
    print(s, "done")
