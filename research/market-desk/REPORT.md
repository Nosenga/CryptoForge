# CryptoForge Market Desk: history replay (Item P8)

Binance 1m data, BTCUSDT + ETHUSDT. In-sample 2019-03-01 to 2024-07-15, out-of-sample (held out) 2024-07-15 to 2026-12-01. Costs: 0.1% fee + 0.02% slip per side. Long only, same entry/exit rules as the bot.

Router = strategy only trades when its market style fits (trend strategies need ADX>=25 and price above the 1h SMA50, range strategies need ADX<20) AND daily close > SMA50 AND volatility not wild.

## Held-out results (avg % per trade / account %)

| Symbol | Strategy | As is: trades | avg | acct | Router: trades | avg | acct |
|---|---|---|---|---|---|---|---|
| BTC | MA Crossover | 137 | -0.31 | -19.1 | 87 | -0.28 | -11.6 |
| BTC | RSI | 34 | -0.38 | -4.2 | 19 | -0.25 | -1.6 |
| BTC | MACD | 238 | -0.28 | -23.6 | 158 | -0.26 | -15.2 |
| BTC | Bollinger Reversion | 690 | -0.23 | -55.5 | 355 | -0.23 | -33.3 |
| BTC | Confluence | 987 | -0.24 | -61.5 | 578 | -0.25 | -43.4 |
| BTC | Volume Breakout | 429 | -0.29 | -34.2 | 249 | -0.22 | -16.6 |
| BTC | MicroTarget | 2881 | -0.24 | -96.9 | 541 | -0.23 | -46.3 |
| ETH | MA Crossover | 132 | -0.18 | -11.7 | 65 | -0.18 | -6.0 |
| ETH | RSI | 41 | -0.40 | -5.3 | 18 | -0.14 | -0.9 |
| ETH | MACD | 231 | -0.43 | -32.8 | 119 | -0.44 | -19.0 |
| ETH | Bollinger Reversion | 709 | -0.28 | -62.7 | 300 | -0.27 | -33.8 |
| ETH | Confluence | 965 | -0.23 | -58.2 | 464 | -0.25 | -36.8 |
| ETH | Volume Breakout | 427 | -0.19 | -24.5 | 206 | -0.01 | -1.0 |
| ETH | MicroTarget | 3122 | -0.27 | -98.6 | 461 | -0.25 | -44.4 |

Buy and hold over the held-out window: BTC -2.1%, ETH -48.8%.

## Verdict

- The router cut trades by about half and roughly halved account losses on every strategy, both coins.
- It did not turn any strategy positive. Average loss per trade barely moved (about -0.15% to -0.45%), so the strategies themselves have no edge after fees.
- Closest to break-even: ETH Volume Breakout with the router, -0.01%/trade held-out (t -0.08), but -0.07% in-sample. Not proven.
- So the Market Desk is useful as a safety filter and an explainer (it tells you why each trade was skipped), not as a profit engine. It runs paper only.
