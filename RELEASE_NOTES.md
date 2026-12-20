# 🚀 CryptoForge v1.0.0 Release Notes

**Release Date:** December 7, 2026
**Status:** Production Ready (Testnet Validated)
**Repository:** [CryptoForge](https://github.com/Nosenga/CryptoForge)

## 📖 Overview
CryptoForge is the dedicated C#/.NET 8 execution engine powering the Spot Crypto division of the TradeForge ecosystem. This v1.0.0 release marks the completion of a rigorous security, logic, and architecture audit. The platform is fully capable of autonomous multi-timeframe trading, dynamic regime switching, and exchange-side OCO protection.

---

## 🛡️ Audit & Hardening Status: COMPLETE
All findings from the multi-agent security and logic audits (Items 1–5, P3, P4, P5, Startup Gate) have been successfully addressed and approved. 

**Key Fixes Implemented in v1.0.0:**
*   **Concurrency & Data Integrity:** Locked trade paths with `SemaphoreSlim`, implemented `RowVersion` tokens on the Portfolio, and added exponential backoff for rate limits.
*   **Execution Safety:** Fixed the "ghost order" race condition. Orders now save as `Pending` *before* hitting the exchange.
*   **OCO Protection:** Upgraded the database to store `OcoListId` in a dedicated column. The bot now safely aborts a close order if the OCO cancellation fails, preventing naked short positions.
*   **Multi-Timeframe Engine:** Separated the 1H Macro Trend (SMA50/ADX) from the 15m execution logic to prevent choppy market losses.
*   **Micro-Target Math:** The scalper now calculates a net-correct profit target using `(1 + fee) * (1 + target) / (1 - fee)` to ensure real profit after Binance fees.
*   **Fail-Closed Startup Gate:** The bot will refuse to start if the `ReconciliationGate` cannot verify open positions on the exchange.

---

## Paper shorts: Market Desk + Daily Trend Short (2026-12-20)
- Paper only. Spot can't short and nothing here places orders or creates Trades; shorts are Signals saved with IsExecuted = true under sources no StrategyType maps to.
- Daily Trend Short (`DailyTrendHoldService.EvaluateShortAsync`, source "Daily Trend Short (1d, paper)"): short while the daily close is at or below its 50-day SMA, cover above. Scored at 0.05% futures fee per side, funding left out. Shown on Paper Trend beside the long side, with a long + short total. `TradingBot:DailyTrendShort:Enabled` (default true).
- Market Desk paper shorts (`PaperShortService`): when the desk is on, an active strategy's sell signal with no open long opens a paper short if `MarketDeskService.RouteShort` fits (trend styles: trending + downtrend; range styles: ranging, not uptrend; never wild/choppy/unknown). Covered at entry + strategy SL%, entry - strategy TP% (checked on closed 15m candles, stop assumed first), or the strategy's next buy signal. Volume Breakout and Micro-Target send no sell signals, so they never short. `TradingBot:PaperShorts:Enabled` (default true). Desk page: Short column per strategy + Paper shorts table.
- Backtest warning (project files cryptoforge/shorts/REPORT.md): both short ideas lost over 2020-2026 and only paid in the 2025-26 downtrend.
- No order placement, OCO, fee, drift, cap, pause or expiry code touched.
- Tests: 233 passed, 0 failed (sandbox Linux .NET SDK 8.0; 18 new in PaperShortTests.cs).

## Daily/hourly history backfill for testnet (2026-12-20)
- The Spot testnet only keeps a few weeks of candles (history in the DB started 2026-12-01), so the 50-day average on daily candles was empty. Market Desk showed TREND "Unknown" and skipped every buy, and the Daily Trend Hold paper test could not start.
- `BinancePriceFeed.GetHistoricalCandlesAsync`: on testnet, for 1h/4h/1d only, the part of the requested window the testnet doesn't have is filled from Binance's keyless public market-data host (`https://data-api.binance.vision`). No API key is sent there, and testnet candles win wherever both exist. Switch off with `TradingBot:Binance:PublicHistoryBackfill=false`.
- No order placement, OCO, fee, drift, cap, pause or expiry code touched.
- Tests: 215 passed, 0 failed (sandbox Linux .NET SDK 8.0; 9 new in PublicHistoryBackfillTests.cs).

## Item P8: Market Desk router (paper only, 2026-12-20)
- New `MarketDeskService`: rule-based agents read the DB each cycle (TREND = 1d close vs SMA50 and 1h close vs SMA50, REGIME = 1h ADX 25/20, VOLATILITY = 1h ATR% vs its 90-day median, NEWS = advisory only) and route each buy signal to strategies whose style fits the market. A buy that does not fit is skipped with `RejectionReason` "Market Desk: ...". Sells are never blocked.
- On by default in Paper mode only (`TradingBot:MarketDesk:Enabled` overrides). While on, `RegimeManagerWorker` stops pausing/resuming strategies so the desk is the single gate. Order placement, OCO, fees, caps and expiry are unchanged.
- New page `/Desk` (Market Desk): agent cards, router table per symbol, skip/pass log, paper results per strategy. Nav link added.
- History replay (research/market-desk/REPORT.md): router roughly halves losses but every strategy stays negative held-out after fees.
- Tests: 206 passed, 0 failed (`dotnet test Trading_Bot_Website.Tests\Trading_Bot_Website.Tests.csproj --no-restore`, sandbox Linux .NET SDK 8.0, appsettings.json copied from example). 26 new in MarketDeskTests.cs.

## Daily Trend Hold scoring + TradeForge design (2026-12-19)
- Daily Trend Hold (paper): the first daily check is now always recorded (as `Hold` when out of trend) so the test has a fixed start. The Paper Trend page compares trend-hold (closed trades compounded with the open trade at today's price) against buy-and-hold from that same start, net of 0.1% fees per side, and shows the edge in points. Paper only: still no orders, no Trades.
- Telegram paper message covers the new start marker.
- Design: new layout copied from the TradeForge frontend (navbar with icons, logo, mode badge, avatar and logout, mobile menu, footer with risk warning, ambient sparkline, favicon). New files `Views/Shared/_Logo.cshtml`, `wwwroot/css/tradeforge-shell.css`, `wwwroot/js/tradeforge-shell.js`, `wwwroot/favicon.svg`. Decorative candle canvases removed from `obsidian.js` (live prices kept). Page headings restyled.
- Mode badge reads "LIVE (TESTNET)" when Mode is Live with UseTestnet on.
- No order placement, OCO, fee, drift, daily cap, pause or expiry code was touched.
- Repo hygiene: `appsettings.Development.json.backup` and `check_balance.py` untracked (kept locally) and git-ignored.
- Tests: 180 passed, 0 failed, 0 skipped (`dotnet test`, Linux .NET 8.0.134 sandbox; adds two ledger tests, start-marker test replaces the old "out of trend records nothing" test).

## ForgeHub Telegram reports (read-only, 2026-12-18)
- New `Services/TelegramReporter.cs`: every 30 s it reads `Trades` and the Daily Trend Hold `Signals` and sends opens, closes (with P&L) and paper moves to the shared ForgeHub Telegram bot, tagged "🪙 CryptoForge".
- Read only: no order placement, OCO, fee, drift, daily cap, pause or expiry code was touched. The first scan after a start only sets the starting point, so nothing is replayed.
- Secrets only from user-secrets or env: `TradingBot:Telegram:BotToken`, `TradingBot:Telegram:ChatId`. Blank = off.
- Tests: 178 passed, 0 failed, 0 skipped (`dotnet test ... --no-restore`, local PC, adds `TelegramReporterTests`).

---

## Item P7: Daily Trend Hold (paper only) and losing strategies switched off (2026-12-12)
Approved by Godfrey on 2026-12-12 after the honest backtest (`research/honest-backtest/REPORT.md`).

*   **Finding:** all 7 existing strategies lost money after 0.1% fees on BTCUSDT and ETHUSDT, 2019 to Nov 2026, in both the older and the newest 30% of the data. They stay in the code but are switched off in `tradingbot.db` (Status Paused, PausedBy Manual). Backup taken first: `tradingbot.db.bak-20261212-p7`.
*   **New:** `DailyTrendHoldService` + `DailyTrendHoldWorker`. Hourly, on closed daily candles: hold while close > 50-day SMA, otherwise USDT. Records state-change signals under `Daily Trend Hold (1d, paper)`, saved as already processed. No StrategyType maps to that source, so the auto-trading loop never acts on them. No orders, no Trades rows, no broker calls.
*   **Page:** Strategies > "Daily Trend Hold (paper)" (`/Strategy/PaperTrend`) shows state, paper trades and results net of fees.
*   **Untouched:** order placement, OCO, fee math, drift guard, daily cap, pause logic, signal expiry. No migration (uses existing Signals and MarketData tables, new `1d` timeframe rows).
*   **Switch off:** `TradingBot:DailyTrendHold:Enabled = false`.
*   **Tests:** 177 passed, 0 failed, 0 skipped (170 before + 7 new in `DailyTrendHoldTests`). Run on Linux, .NET 8.0.134, with a local `appsettings.json` copied from the example so `LiveGateTests` can find it.

---

## 🧪 Test Coverage
*   **160 Automated Tests Passing**
*   Coverage includes: concurrency, DB migrations, fee math, regime flips, OCO safety, multi-timeframe logic, signal expiry, and dashboard reasoning.

---

## ⚠️ Runbook & Safety Warnings
**Operators must read this before running in Live Mode.**

1.  **Imported Positions:** If the bot restarts and imports an orphaned position from the exchange, it has **no exchange-side protection** (no OCO) until manually verified. Look for the yellow `[!] Verify Import` button on the Trading page. Entering the correct entry price clears the warning and allows the bot to place an OCO.
2.  **Testnet Environment:** Binance Testnet is for testing API behavior (OCOs, rate limits, fills) only. Testnet prices are synthetic and **must not** be used to evaluate strategy profitability.
3.  **Live Trading Gate:** Real money trading requires `Mode: Live`, `UseTestnet: false`, `EnableLiveOrders: true`, AND the `LiveTradingAcknowledged` flag to be set securely via **user-secrets or environment variables**. Setting this in `appsettings.json` will not bypass the gate.
4.  **Arming does not survive a restart (by design).** The armed state lives only in memory (`SafetyService`). Every restart, crash or redeploy starts **disarmed**, and entries are then recorded as `SHADOW_MODE` even though the startup banner still says "LIVE ORDERS ENABLED". The banner describes the configured mode, not the armed state. After any restart, re-arm on purpose (with approval) and check that the next trade's `Notes` hold Binance order IDs rather than `SHADOW_MODE`.
5.  **Keep the run log across restarts.** Start the bot with append redirection (`>>`) or a dated log file. Overwriting `bot_run.log` on restart erased the only log record of trade #6.

---

## 🗺️ The Roadmap: What's in Store for V2?
The infrastructure is now stable, secure, and fast. V2 will focus on transforming CryptoForge from a rule-based system into an **Agentic Trading Platform**.

*   **The AI Agent Architecture:** Integrating LLMs (Gemini Flash/Llama 3) to read full news articles and assign volatility-weighted sentiment scores.
*   **Exchange-Side Trailing Stops:** Dynamically cancelling and replacing OCOs on Binance as the price moves.
*   **Telegram Alerts & Remote Control:** Real-time notifications and `/arm`, `/disarm`, `/status` commands.
*   **Walk-Forward Backtesting:** Advanced historical testing to prevent overfitting.
*   **Dockerization & Cloud Deployment:** One-click deployment to a $5/month DigitalOcean droplet.

---
*Built with passion, deep-seeking, and a lot of coffee. We ball.* 🏀🚀
## Testnet Soak Run Log
- **Start Time:** 2026-12-10 08:33:51 UTC
- **Mode:** Live (Testnet API)
- **Armed Status:** ARMED
- **Active Strategies:** Micro-Target Scalper (Only)
- **Starting Equity:** $10,010.57

### Soak run incident, 2026-12-10
- **Trade #6** (06:30:16 UTC, Micro-Target Scalper, BTCUSDT): the entry filled on Testnet, the OCO was refused locally because the post-fee quantity (0.00204795) was not aligned to the 0.00001 step size, and the emergency-close path sold 0.00204 about 3 s later. About 0.00000795 BTC of dust is left on the account. Recorded P&L (−0.686) counts the BTC entry fee twice and books the dust as a loss; the real result is about −0.199. Fix proposed in `ITEM_P6_OCO_QUANTITY_ROUNDING.md` (awaiting approval).
- **The bot was restarted after trade #6** and came up **disarmed** (see Runbook item 4). Trade #7 (06:45 UTC) is `SHADOW_MODE`. The "Armed Status: ARMED" line above does not apply after that restart, so results from that point are shadow results, not Testnet API evidence.
- Micro-Target Scalper stays on hold for live trading until Item P6 is approved, implemented and verified.

### Item P6: OCO quantity rounding and fee accounting (2026-12-10)
- **Status:** approved and implemented; not yet committed. Testnet verification (item section 5) is still outstanding and needs explicit approval to arm.
- **Changes:** post-fee quantity rounded down to the exchange step on entry and in pending reconciliation; leftover recorded as `DUST_QTY=` in `Notes`; `TotalValue` is now the cost of the tracked quantity, so base-asset fees count once; OCO skipped and trade flagged when below min notional; a successful emergency close records `OCO_FAILED; emergency closed: <reason>`. New `IBrokerClient.MeetsMinNotionalAsync`.
- **Tests:** 10 new in `QuantityRoundingTests.cs`; 2 `TotalValue` expectations in `PendingTradeTests.cs` updated to the new cost-basis rule.
- **Test run (2026-12-10, operator machine, `dotnet test`, .NET 8.0.20):** total 170, passed 170, failed 0, skipped 0.

### UI: TradeForge theme and trading.js (2026-12-10)
- **Changes:** front end only. New `wwwroot/css/tradeforge.css` theme; Razor layout fixes; confirmation before deleting a strategy; restored `wwwroot/js/trading.js` (price from `GET /Trading/GetPrice` on load, on symbol change and every 5 s; position sizer: quantity = risk amount / stop-loss distance). README rewritten. No C# service, order, OCO or fee logic changed.
- **Build:** `dotnet build`, 0 warnings, 0 errors.
- **Test run (2026-12-10, operator machine, `dotnet test --no-restore`, .NET 8):** total 170, passed 170, failed 0, skipped 0.
