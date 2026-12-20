# Item P8: Market Desk (market intelligence router), paper only

Status: PROPOSED 2026-12-20, waiting for Godfrey's approval. Nothing built yet.

## What Godfrey asked
Scan BTC and ETH, work out how the market is behaving, and trade only with a strategy that fits that behaviour. If no strategy fits a would-be order, skip it and give a reason. Use AI agents like ScalpForge's AI Desk where possible.

## What CryptoForge already does
- `SignalService.GetMarketRegimeAsync`: 1h ADX >= 25 Trending, < 20 Ranging, else Choppy.
- `RegimeManagerWorker` (hourly): pauses or resumes MA, MACD, Bollinger Bands (trend) and RSI, Bollinger Reversion (range) by regime. Confluence, Volume Breakout and MicroTarget are not routed.
- The trading loop already writes a `RejectionReason` on skipped signals ("Strategy paused by regime.", caps, balance, ...). The dashboard shows only the last 3.
- The honest backtest (Dec 12) already used these regime gates, and all 7 strategies still lost after fees. **So a router alone can't create an edge.** Its value is fewer bad trades, plain reasons for each skip, and a fair forward test against trend-hold and buy-and-hold.

## Proposal
1. **Agents** (rule-based, same idea as ScalpForge AI Desk; each gives a reading and a short reason):
   - TREND: daily close vs 50-day SMA and 1h close vs 1h SMA50 -> Up / Down / Mixed.
   - REGIME: 1h ADX -> Trending / Ranging / Choppy (existing thresholds).
   - VOLATILITY: 1h ATR% vs its 90-day median -> Calm / Normal / Wild.
   - NEWS: existing CoinTelegraph sentiment score (optional free LLM later; off by default).
   - RISK: kill switch, daily caps, open positions, balance (existing checks, shown not changed).
   - ROUTER: picks the strategy that fits, or skips.
2. **Fit table** (long-only spot):
   - Up + Trending: MA Crossover, MACD, Confluence, Volume Breakout.
   - Ranging (not Down): RSI, Bollinger Reversion, MicroTarget.
   - Down trend, Choppy, or Wild volatility: no buys. Skip with reason.
   - Sells and exits are never blocked.
3. **Gate**: one new check in the auto-trading loop before a BUY reaches order placement. If the signal's strategy doesn't fit, write a reason like "RSI buy skipped: market is Trending (ADX 31), RSI only trades ranges" and mark it processed. Strategies stay Active, so every skip is visible. `RegimeManagerWorker` pause/resume is turned off while the desk is on (config `TradingBot:MarketDesk:Enabled`, default true in Paper, false otherwise).
4. **Market Desk page**: an agent card per symbol (reading + reason), the router's verdict, a log of taken and skipped signals with reasons, and per-regime results per strategy.
5. **Backtest before trusting it**: replay the router on Binance BTC/ETH 2019-2026 with the honest-backtest tool, same fees, same held-out split, and report whether routing beats each strategy alone, trend-hold and buy-and-hold.

## Not touched
Order placement, OCO, fee maths, drift guard, daily cap, pause logic for manual pauses, signal expiry. Paper mode only unless Godfrey approves otherwise later.

## Tests
Fit table (each regime x strategy), skip reasons written and signal marked processed, sells pass through, desk off = old behaviour, page renders. Record totals in RELEASE_NOTES.md.
