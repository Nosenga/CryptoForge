# Item P7: Daily Trend Hold (paper only) + switch off losing strategies

Status: approved by Godfrey, 2026-12-12 ("Yeah go ahead and try").

## Why
`research/honest-backtest/REPORT.md` replayed all 7 strategies on Binance 1-minute data
(BTCUSDT, ETHUSDT, 2019 to Nov 2026) with 0.1% fees and slippage. Every strategy lost money
on both the older data and the held-out newest 30%. None of 192 tested tweaks fixed that.
The only rule that held up was a slow daily trend-hold, and it is not proven (t-stat < 2,
25-35% wins), so it runs on paper only.

## Rule
- Timeframe: closed daily (`1d`) Binance candles, refreshed hourly (100 candles).
- Hold when the latest closed daily close > its 50-day SMA. Otherwise sit in USDT.
- A signal is recorded only when the wanted state changes. Paper fill = that daily close.
- Paper results are net of 0.1% fee per side.

## Scope (what changes)
- New: `Services/DailyTrendHoldService.cs`, `Services/DailyTrendHoldWorker.cs`,
  `Views/Strategy/PaperTrend.cshtml`, `Trading_Bot_Website.Tests/DailyTrendHoldTests.cs`.
- Small edits: `Program.cs` (register service + worker), `StrategyController.cs`
  (read-only `PaperTrend` action), `Views/Strategy/Index.cshtml` (link),
  `appsettings.example.json` (`DailyTrendHold:Enabled`).
- Data: strategies 1-7 set to Status Paused / PausedBy Manual in `tradingbot.db`
  (backup `tradingbot.db.bak-20261212-p7`). Code for them is kept.

## Not changed
Order placement, OCO, fee math, drift guard, daily cap, pause logic, signal expiry. No migration.

## Safety
Paper signals are saved with `IsExecuted = true` and a source that no StrategyType maps to.
A test (`Auto_trading_never_acts_on_paper_signals_even_if_unprocessed`) runs the auto-trading
cycle with every strategy active and an unprocessed paper Buy, and checks that no order,
OCO or trade happens.

## How to judge it
After a few months, compare the paper result and drawdown with simply holding BTC/ETH over
the same dates. Only then discuss any real-money step, as a new item.
