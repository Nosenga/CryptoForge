# CryptoForge honest backtest (2026-12-12)

**Bottom line: none of CryptoForge's 7 strategies makes money after Binance fees, on BTC or ETH, in old data or in the newest 30%.** Every one loses on average, most with t-stats of -3 to -20. That is far too consistent to be bad luck. None of the fixes I tried (trend filter, scale-out, no trailing stop, no sell-signal exits) turned any of them positive on the held-out data. Don't run any of them with real money.

The only thing that held up was a very slow **daily trend-hold** idea, which is not in the bot today: hold BTC/ETH while the daily close is above its 50-day average, sit in USDT otherwise. On the newest 30% it beat buy-and-hold and roughly halved the drawdown. But it wins only 25-35% of trades and its t-stat is under 2, so it is a candidate to paper-trade, not a proven edge.

## How it was tested

- **Data:** free Binance spot 1-minute klines (data.binance.vision), BTCUSDT and ETHUSDT, Jan 2019 to Nov 2026 (4.16M candles each). Built 15m and 1h candles from them.
- **Rules replayed exactly as the code does** (`Services/SignalService.cs`, `Services/TradingBotService.cs`, `Services/MarketDataService.cs`):
  - Same indicators and maths: SMA20/50, EMA12/26 MACD with 9 signal, the simple-average RSI14 the code uses, BB(20, 2), ATR14, Wilder ADX14.
  - Same gates: trend buys (MA, MACD, Confluence, Volume Breakout) need 1h close > 1h SMA50 and 1h ADX >= 25. RSI and Bollinger Reversion buys need 1h ADX < 20. MicroTarget is RSI < 45 with no trend gate (that's what the code does, even though its description says "during a bullish hourly trend").
  - Same exits: stop and target from each Strategy row in `tradingbot.db` (for example MA 2%/5%, MicroTarget 2%/0.5% with the fee-adjusted target formula). The 2x 1h-ATR trailing stop is checked every minute (the bot checks every 5s). Sell signals close the long. One position per strategy. MicroTarget is capped at 5 trades per 24h. Drift guard is 0.1% for MicroTarget and 0.5% for the rest.
  - Entry is at the next minute's open after the 15m candle closes.
- **Costs:** 0.1% fee per side (the bot's own `FeeRate`), plus 0.02% slippage on each market fill (stress test: 0.05%). Stops fill at the stop or worse if price gaps through it. Targets fill at the limit price.
- **Held-out split:** 2019-03 to 2024-07-15 is the older "tune" set. 2024-07-15 to 2026-11 (newest ~30%) is the judging set. I picked improvements on the older set only and then scored them once on the newest set.
- **Account column:** compounds each trade at the bot's sizing (1% risk ÷ stop %, so 50% of the account for a 2% stop), ignoring the 100 USDT cap. Real runs would trip the 3% daily-loss and 10% drawdown kill switches long before the -90% to -100% figures. Read those as "would hit the kill switch", not as literal losses.

## Results: the bot as it is today (0.02% slippage)

Buy-and-hold for comparison: **BTC +1,594% older / -2% newest; ETH +2,469% older / -49% newest.**

### BTCUSDT
| Strategy | Split | Trades | Win % | Avg net % / trade | t-stat | Account result | Max drawdown |
|---|---|---|---|---|---|---|---|
| MA Crossover | older (tune) | 407 | 28% | -0.28% | -3.7 | -44% | -47% |
| MA Crossover | newest 30% | 137 | 28% | -0.31% | -3.8 | -19% | -21% |
| RSI | older (tune) | 93 | 34% | -0.43% | -3.3 | -13% | -13% |
| RSI | newest 30% | 34 | 35% | -0.38% | -3.2 | -4% | -4% |
| MACD | older (tune) | 593 | 21% | -0.25% | -4.1 | -45% | -45% |
| MACD | newest 30% | 238 | 21% | -0.28% | -4.7 | -24% | -24% |
| Bollinger Reversion | older (tune) | 1645 | 45% | -0.26% | -11.5 | -89% | -89% |
| Bollinger Reversion | newest 30% | 690 | 40% | -0.23% | -9.5 | -55% | -56% |
| Confluence | older (tune) | 2330 | 27% | -0.24% | -13.9 | -89% | -89% |
| Confluence | newest 30% | 987 | 24% | -0.24% | -13.2 | -62% | -62% |
| Volume Breakout | older (tune) | 1028 | 34% | -0.15% | -2.4 | -41% | -48% |
| Volume Breakout | newest 30% | 429 | 29% | -0.29% | -4.9 | -34% | -35% |
| MicroTarget | older (tune) | 6748 | 60% | -0.23% | -19.2 | -100% | -100% |
| MicroTarget | newest 30% | 2881 | 51% | -0.24% | -15.5 | -97% | -97% |

### ETHUSDT
| Strategy | Split | Trades | Win % | Avg net % / trade | t-stat | Account result | Max drawdown |
|---|---|---|---|---|---|---|---|
| MA Crossover | older (tune) | 369 | 31% | +0.02% | 0.2 | +2% | -16% |
| MA Crossover | newest 30% | 132 | 31% | -0.18% | -1.3 | -12% | -18% |
| RSI | older (tune) | 106 | 44% | -0.24% | -1.6 | -8% | -9% |
| RSI | newest 30% | 41 | 39% | -0.40% | -2.5 | -5% | -5% |
| MACD | older (tune) | 595 | 27% | -0.13% | -1.7 | -28% | -34% |
| MACD | newest 30% | 231 | 18% | -0.43% | -5.8 | -33% | -33% |
| Bollinger Reversion | older (tune) | 1700 | 47% | -0.30% | -11.0 | -92% | -93% |
| Bollinger Reversion | newest 30% | 709 | 46% | -0.28% | -7.8 | -63% | -63% |
| Confluence | older (tune) | 2392 | 30% | -0.22% | -10.5 | -88% | -88% |
| Confluence | newest 30% | 965 | 28% | -0.22% | -8.8 | -58% | -60% |
| Volume Breakout | older (tune) | 1081 | 35% | -0.13% | -1.9 | -40% | -45% |
| Volume Breakout | newest 30% | 427 | 32% | -0.19% | -2.1 | -24% | -26% |
| MicroTarget | older (tune) | 7279 | 64% | -0.24% | -19.6 | -100% | -100% |
| MicroTarget | newest 30% | 3122 | 61% | -0.27% | -14.9 | -99% | -99% |

At 0.05% slippage every row gets worse. Not one turns positive.

### Why they lose
- **Fees eat the small moves.** A round trip costs about 0.24% with slippage. Most of these strategies aim for moves not much bigger than that.
- **MicroTarget looks good on win rate (51-64%) but loses money.** Wins are about +0.5%, losses about -1.1% to -1.7%. With an hourly trend gate added (as its description intends) it still loses: -0.23%/trade on BTC and -0.28% on ETH in the newest data, t about -7.
- **Confluence and Bollinger Reversion churn.** Their sell rules fire almost every candle ("MACD below signal", "close back above SMA20"), so they pay fees thousands of times for tiny moves.
- **The 2x 1h-ATR trailing stop is tight on 15m trades**, so most trend trades get stopped out before reaching the 5-7% targets (for example only 1 of 137 BTC MA trades hit target in the newest data).

## Improvements tested (picked on old data, judged on newest 30%)

I tried every combination of: trailing stop on/off × daily 200-day trend filter on/off × scale-out (half at 1R, stop to entry) on/off × sell-signal exits on/off. That's 192 variants across 7 strategies and 2 coins.

- Only 15 of 192 were positive on the old data, and none were statistically meaningful (best t = 0.86).
- On the newest 30%, those 15 were all negative or flat (best: BTC RSI with the daily filter, -0.06%/trade on 17 trades).
- **Scale-out** raised win rates (MicroTarget to about 74%) but did not fix the average. Same lesson as on SignalForge.
- **Daily trend filter** cut trade counts but did not make any 15m strategy profitable.
- **News guard:** I can't backtest this honestly. There's no free archive of historical crypto news sentiment. The bot already has a news veto in log-only mode (`TradingBot:News:EnforceVeto=false`).

### The one idea that held up: daily trend-hold (not in the bot)
Rule: at each daily close, if close > 50-day SMA, hold (buy at next open); otherwise sell to USDT. I picked the 50-day period on old data (50 beat 100 and 200 there). Costs included.

| Coin | Split | Trend-hold | Max DD | Buy-and-hold | Max DD | Trades | Win % | t-stat |
|---|---|---|---|---|---|---|---|---|
| BTC | older | +2,916% | -58% | +1,597% | -77% | 45 | 29% | 1.6 |
| BTC | newest 30% | **+53%** | **-26%** | -1% | -53% | 28 | 25% | 0.9 |
| ETH | older | +1,920% | -55% | +2,474% | -79% | 55 | 26% | 1.7 |
| ETH | newest 30% | **+140%** | **-30%** | -49% | -68% | 17 | 35% | 1.4 |

Honest caveats: few trades, a low win rate (lots of small losses, a few big wins), and t-stats under 2. It also only looks great here because the newest period was flat-to-down for buy-and-hold. In a straight bull run it would lag buy-and-hold, as it did on ETH older. Its real benefit is a smaller drawdown, not a proven edge.

## Proposed items for your approval (none implemented)

1. **Keep all 7 current strategies off real money.** Testnet runs can still check API behaviour, as CLAUDE.md says, but they won't show an edge, because there isn't one.
2. **Pause Confluence and Bollinger Reversion on Testnet too.** They're the worst churners (around 1,000 trades in the newest 30% each, t of -8 to -13) and they spam signals.
3. **Fix the MicroTarget description/code mismatch.** Either add the hourly trend gate the description promises, or change the description. The gate doesn't make it profitable (tested), so the honest choice is to leave it paused. This would touch signal logic, so it's a written item.
4. **New candidate strategy, paper/Testnet only: "Daily Trend Hold".** BTC/ETH, daily candles, hold while close > SMA50, exit below. It needs a new StrategyType plus daily candles in `MarketDataService`, and it must not touch order placement, OCO, fees, drift guard, caps, pause or expiry. Judge it after several months in R and drawdown versus buy-and-hold.
5. **News guard: measure before enforcing.** Keep the veto log-only. Add a small report of what it would have vetoed and how those trades did, so there's evidence before anyone sets `EnforceVeto=true`.
6. **Security (separate from strategy).** Commit `2dcf250` on `main` added `appsettings.Development.json.backup` and `check_balance.py`. Both contain Binance **Testnet** API keys, and `tradingbot_backup.db` was pushed in the same commit. Rotate those Testnet keys on testnet.binance.vision and remove the files from the repo. If the repo is public, assume the keys are already seen.

## Not modelled
The regime manager's hourly pause/resume (the signal gates already cover the same ADX rules), portfolio-wide kill switches, the 10-position cap across strategies, exchange tick/lot rounding, and the 5-second vs 1-minute stop polling (1-minute is slightly kinder to the bot because the trailing stop ratchets on each minute's high).

## Reproduce
Folder `research/honest-backtest/` (also in project files `cryptoforge/backtest/`). Needs Python with pandas and numpy:
```
python fetch.py        # downloads ~400 MB of free Binance klines, builds *_1m.pkl
python run_base.py     # the bot as-is, both splits, 0.02% and 0.05% slippage
python run_var.py      # the 192 improvement variants
python trendhold.py    # daily trend-hold vs buy-and-hold
python trendtrades.py  # trend-hold per-trade stats
```
