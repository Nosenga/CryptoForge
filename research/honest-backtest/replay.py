"""CryptoForge honest replay.

Re-implements the live bot's signal rules (Services/SignalService.cs) and exit
rules (Services/TradingBotService.cs: fixed SL/TP from Strategy row, 2x 1h-ATR
trailing stop checked by the monitor, sell signals as exits, MicroTarget fee-adjusted
target and 5-per-24h cap, drift guard) on Binance spot 1m klines.

Research only. Nothing here touches the bot.
"""
import numpy as np, pandas as pd

FEE = 0.001          # Binance spot taker/maker 0.1% (what the bot uses)

# Strategy rows from tradingbot.db (Strategies table), 2026-12-12
STRATS = {
    "MA Crossover":       dict(sl=2.0, tp=5.0, db_symbol="BTCUSDT"),
    "RSI":                dict(sl=3.0, tp=6.0, db_symbol="BTCUSDT"),
    "MACD":               dict(sl=2.5, tp=7.0, db_symbol="BTCUSDT"),
    "Bollinger Reversion":dict(sl=2.0, tp=4.0, db_symbol="BTCUSDT"),
    "Confluence":         dict(sl=2.5, tp=5.0, db_symbol="ETHUSDT"),
    "Volume Breakout":    dict(sl=3.0, tp=6.0, db_symbol="BTCUSDT"),
    "MicroTarget":        dict(sl=2.0, tp=0.5, db_symbol="BTCUSDT"),
}


def resample(m1, rule):
    o = m1.resample(rule, label="left", closed="left")
    df = pd.DataFrame({"o": o["o"].first(), "h": o["h"].max(), "l": o["l"].min(),
                       "c": o["c"].last(), "v": o["v"].sum()}).dropna()
    return df


def ema_seeded(x, n):
    x = np.asarray(x, float); out = np.full(len(x), np.nan)
    if len(x) < n: return out
    out[n - 1] = x[:n].mean(); k = 2 / (n + 1)
    for i in range(n, len(x)):
        out[i] = (x[i] - out[i - 1]) * k + out[i - 1]
    return out


def indicators(df):
    c, h, l = df.c.values, df.h.values, df.l.values
    pc = np.r_[np.nan, c[:-1]]
    tr = np.nanmax(np.vstack([h - l, np.abs(h - pc), np.abs(l - pc)]), axis=0)
    tr[0] = h[0] - l[0]
    df["ATR"] = pd.Series(tr, index=df.index).rolling(14).mean()
    # ADX (Wilder, as CalculateADX)
    up = h - np.r_[np.nan, h[:-1]]; dn = np.r_[np.nan, l[:-1]] - l
    pdm = np.where((up > dn) & (up > 0), up, 0.0); ndm = np.where((dn > up) & (dn > 0), dn, 0.0)
    pdm[0] = ndm[0] = 0; p = 14; n = len(df); adx = np.full(n, np.nan)
    str_ = tr[1:p + 1].sum(); sp = pdm[1:p + 1].sum(); sn = ndm[1:p + 1].sum(); dxsum = 0; prev = None
    for i in range(p, n):
        if i > p:
            str_ += tr[i] - str_ / p; sp += pdm[i] - sp / p; sn += ndm[i] - sn / p
        pi = 0 if str_ == 0 else 100 * sp / str_; ni = 0 if str_ == 0 else 100 * sn / str_
        dx = 0 if pi + ni == 0 else 100 * abs(pi - ni) / (pi + ni)
        if i < 2 * p - 1: dxsum += dx; continue
        prev = (prev * (p - 1) + dx) / p if prev is not None else (dxsum + dx) / p
        adx[i] = prev
    df["ADX"] = adx
    s = df.c
    df["SMA20"] = s.rolling(20).mean(); df["SMA50"] = s.rolling(50).mean()
    e12 = ema_seeded(c, 12); e26 = ema_seeded(c, 26)
    macd = e12 - e26; df["MACD"] = macd
    sig = np.full(n, np.nan); first = 25
    sig[first:] = ema_seeded(macd[first:], 9); df["MACDSIG"] = sig
    ch = s.diff(); g = ch.clip(lower=0).rolling(14).mean(); lo = (-ch.clip(upper=0)).rolling(14).mean()
    rsi = 100 - 100 / (1 + g / lo); rsi[lo == 0] = 100; df["RSI"] = rsi
    sd = s.rolling(20).std(ddof=0)
    df["BBU"] = df.SMA20 + 2 * sd; df["BBL"] = df.SMA20 - 2 * sd
    return df


def build(m1):
    m15 = indicators(resample(m1, "15min"))
    h1 = indicators(resample(m1, "1h"))
    # latest CLOSED 1h candle at the close of each 15m candle
    h1c = h1[["c", "SMA50", "ADX", "ATR"]].copy(); h1c.index = h1c.index + pd.Timedelta("1h")
    h1c.columns = ["h1c", "h1SMA50", "h1ADX", "h1ATR"]
    close15 = m15.index + pd.Timedelta("15min")
    j = pd.merge_asof(pd.DataFrame({"t": close15}), h1c.reset_index().rename(columns={"t": "t"}),
                      left_on="t", right_on=h1c.index.name or "index", direction="backward")
    for col in h1c.columns: m15[col] = j[col].values
    m15["h1ATR_close"] = m15["h1ATR"]
    return m15


def signals(m):
    """Return dict source -> (buy bool array, sell bool array) exactly as SignalService."""
    bull = (m.h1c > m.h1SMA50) & (m.h1ADX >= 25)
    ranging = m.h1ADX < 20
    p = m.shift(1); out = {}
    # MA
    gc = (p.SMA20 <= p.SMA50) & (m.SMA20 > m.SMA50); dc = (p.SMA20 >= p.SMA50) & (m.SMA20 < m.SMA50)
    out["MA Crossover"] = (gc & bull, dc)
    # MACD zero cross
    out["MACD"] = ((p.MACD < 0) & (m.MACD > 0) & bull, (p.MACD > 0) & (m.MACD < 0))
    # Confluence
    s1 = m.RSI > 75; s2 = ~s1 & (m.MACD < m.MACDSIG)
    b = ~s1 & (m.MACD > m.MACDSIG) & (m.RSI > 50) & (m.RSI < 70)
    out["Confluence"] = (b & bull, s1 | s2)
    # RSI (buy only when ranging; buy suppressed if close<SMA50)
    rb = (m.RSI < 30) & ~(m.c < m.SMA50); rs = m.RSI > 70
    out["RSI"] = (rb & ranging, rs)
    # Bollinger reversion
    bb = m.c <= m.BBL; bs = ~bb & (m.c >= m.SMA20)
    out["Bollinger Reversion"] = (bb & ranging, bs)
    # Volume breakout (buy only, needs bull)
    av = m.v.shift(1).rolling(20).mean(); ph = m.h.shift(1).rolling(20).max()
    vb = (m.v > av * 1.5) & ((m.c > m.SMA20) | (m.c > ph))
    out["Volume Breakout"] = (vb & bull, pd.Series(False, index=m.index))
    # MicroTarget: RSI < 45, no trend gate in code
    out["MicroTarget"] = (m.RSI < 45, pd.Series(False, index=m.index))
    return {k: (v[0].fillna(False).values.astype(bool), v[1].fillna(False).values.astype(bool)) for k, v in out.items()}


def simulate(m1, m15, buy, sell, sl, tp, micro=False, slip=0.0002, trail=True,
             start=None, end=None, scale_out=None, extra_filter=None, max_hold_bars=None):
    """Return list of trades dicts. One position at a time (per-strategy rule)."""
    t1 = m1.index.values; o1 = m1.o.values; h1 = m1.h.values; l1 = m1.l.values; c1 = m1.c.values
    idx15 = m15.index.values
    # minute index of each 15m close
    pos15 = np.searchsorted(t1, idx15 + np.timedelta64(15, "m"))
    sigpx = m15.c.values; atr = m15.h1ATR.values
    drift = 0.001 if micro else 0.005
    trades = []; i = 0; n15 = len(m15)
    recent = []  # micro cap
    lo = 0 if start is None else np.searchsorted(idx15, np.datetime64(start))
    hi = n15 if end is None else np.searchsorted(idx15, np.datetime64(end))
    k = lo
    while k < hi - 1:
        if not buy[k] or (extra_filter is not None and not extra_filter[k]):
            k += 1; continue
        mi = pos15[k]
        if mi >= len(t1): break
        if micro:
            now = t1[mi]; recent = [x for x in recent if now - x < np.timedelta64(24, "h")]
            if len(recent) >= 5: k += 1; continue
        ref = sigpx[k]; px = o1[mi]
        if px > ref * (1 + drift):  # drift guard
            k += 1; continue
        entry = px * (1 + slip)
        stop = ref * (1 - sl / 100)
        target = entry * (1 + FEE) * (1 + tp / 100) / (1 - FEE) if micro else ref * (1 + tp / 100)
        if stop >= entry or target <= entry: k += 1; continue
        if micro: recent.append(t1[mi])
        qty = 1.0; legs = []; half_done = False; one_r = entry - stop
        cur15 = k; j = mi; exit_reason = None
        # walk minute bars
        while j < len(t1):
            # 15m boundaries crossed -> sell signal check at each 15m close
            while cur15 + 1 < n15 and pos15[cur15 + 1] <= j:
                cur15 += 1
                if sell[cur15] and pos15[cur15] == j:
                    legs.append((qty, o1[j] * (1 - slip))); qty = 0; exit_reason = "sell_signal"; break
            if qty == 0: break
            if l1[j] <= stop:
                fill = min(stop, o1[j]) * (1 - slip)
                legs.append((qty, fill)); qty = 0; exit_reason = "stop"; break
            if scale_out and not half_done and h1[j] >= entry + scale_out * one_r:
                legs.append((qty * 0.5, entry + scale_out * one_r)); qty *= 0.5; half_done = True
                stop = max(stop, entry)
            if h1[j] >= target:
                legs.append((qty, target)); qty = 0; exit_reason = "target"; break
            if trail:
                a = atr[cur15]
                if a == a and a > 0:
                    ns = h1[j] - 2 * a
                    if ns > stop: stop = ns
            if max_hold_bars and (j - mi) >= max_hold_bars:
                legs.append((qty, c1[j] * (1 - slip))); qty = 0; exit_reason = "time"; break
            j += 1
        if qty > 0: legs.append((qty, c1[-1])); exit_reason = "open_at_end"
        gross_exit = sum(q * p for q, p in legs)
        ret = gross_exit * (1 - FEE) / (entry * (1 + FEE)) - 1
        trades.append(dict(t_in=t1[mi], t_out=t1[min(j, len(t1) - 1)], entry=entry, ret=ret,
                           r=ret * entry / one_r, why=exit_reason, mins=j - mi))
        # resume at first 15m candle closing after exit
        k = max(k + 1, cur15 + 1 if cur15 > k else k + 1)
        while k < n15 and pos15[k] <= j: k += 1
    return trades


def stats(trades, sl_pct, m1=None, start=None, end=None):
    if not trades: return dict(n=0)
    r = np.array([t["ret"] for t in trades]) * 100
    f = min(1.0, 1.0 / sl_pct)  # bot sizing: 1% risk / SL%, ignoring the 100 USDT cap
    eq = np.cumprod(1 + f * r / 100); peak = np.maximum.accumulate(np.r_[1, eq])[1:]
    dd = ((eq - peak) / peak).min() * 100
    t = r.mean() / (r.std(ddof=1) / np.sqrt(len(r))) if len(r) > 1 else np.nan
    exp = sum(x["mins"] for x in trades)
    return dict(n=len(r), win=(r > 0).mean() * 100, avg=r.mean(), med=np.median(r), t=t,
                acct=(eq[-1] - 1) * 100, dd=dd, sizing=f * 100, exposure_days=exp / 1440)


def buy_hold(m1, start, end):
    s = m1.loc[start:end]
    return (s.c.iloc[-1] * (1 - FEE) / (s.o.iloc[0] * (1 + FEE)) - 1) * 100
