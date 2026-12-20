using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;

namespace TradingBot.Services
{
    /// <summary>
    /// Item P7: Daily Trend Hold, PAPER ONLY.
    /// Rule: hold while the last closed daily candle closes above its 50-day SMA,
    /// sit in USDT otherwise. Chosen by research/honest-backtest (held-out data).
    ///
    /// This service never talks to the broker and never creates Trades. It only
    /// records state-change signals, saved with IsExecuted = true, under a source
    /// that no StrategyType maps to, so the auto-trading loop can never act on them.
    /// Paper results are worked out from those signals by BuildLedger.
    /// </summary>
    public class DailyTrendHoldService
    {
        public const string Source = "Daily Trend Hold (1d, paper)";
        public const string Timeframe = "1d";
        public const decimal FeeRate = 0.001m; // same 0.1% Binance spot rate the bot uses

        // Paper-only mirror: short while the daily close is at or below its 50-day SMA.
        // Scored at the USDT-M futures taker fee (0.05% per side); funding is left out.
        public const string ShortSource = "Daily Trend Short (1d, paper)";
        public const decimal ShortFeeRate = 0.0005m;

        private readonly AppDbContext _context;

        public DailyTrendHoldService(AppDbContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Looks at the latest closed daily candle and records a paper Buy or Sell
        /// signal when the wanted state differs from the last recorded state.
        /// Returns the new signal, or null when nothing changed.
        /// </summary>
        public async Task<Signal?> EvaluateAsync(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol))
                return null;
            symbol = symbol.Trim().ToUpperInvariant();

            var latest = await _context.MarketData
                .Where(m => m.Symbol == symbol &&
                    m.Timeframe == Timeframe && m.IsClosed)
                .OrderByDescending(m => m.Timestamp)
                .FirstOrDefaultAsync();
            if (latest?.SMA50 is not decimal sma50)
                return null;

            var lastSignal = await _context.Signals
                .Where(s => s.Symbol == symbol && s.Source == Source)
                .OrderByDescending(s => s.CandleTimestamp)
                .ThenByDescending(s => s.Id)
                .FirstOrDefaultAsync();

            if (lastSignal != null && lastSignal.CandleTimestamp >= latest.Timestamp)
                return null; // this candle was already judged

            var wantLong = latest.Close > sma50;
            var isLong = lastSignal?.Type == SignalType.Buy;
            if (lastSignal != null && wantLong == isLong)
                return null;

            // The very first judgement is always recorded, even out of trend, so the
            // paper test has a fixed start date and price to compare buy-and-hold against.
            // Out of trend at the start is recorded as Hold ("start, in USDT").
            var type = wantLong ? SignalType.Buy
                : lastSignal == null ? SignalType.Hold
                : SignalType.Sell;

            var signal = new Signal
            {
                Symbol = symbol,
                Type = type,
                Price = latest.Close,
                Confidence = 50,
                Source = Source,
                Reason = wantLong
                    ? $"Paper only: daily close {latest.Close:0.##} is above the 50-day SMA {sma50:0.##}. Hold."
                    : $"Paper only: daily close {latest.Close:0.##} is at or below the 50-day SMA {sma50:0.##}. Sit in USDT.",
                // Recorded as already processed: nothing may ever execute it.
                IsExecuted = true,
                CandleTimestamp = latest.Timestamp,
                ExpiresAt = latest.Timestamp.AddDays(2)
            };

            _context.Signals.Add(signal);
            await _context.SaveChangesAsync();
            return signal;
        }

        /// <summary>
        /// Paper-only short side: records Sell (open short) when the daily close is at or
        /// below its 50-day SMA and Buy (cover) when it closes above. Never places orders.
        /// </summary>
        public async Task<Signal?> EvaluateShortAsync(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol))
                return null;
            symbol = symbol.Trim().ToUpperInvariant();

            var latest = await _context.MarketData
                .Where(m => m.Symbol == symbol &&
                    m.Timeframe == Timeframe && m.IsClosed)
                .OrderByDescending(m => m.Timestamp)
                .FirstOrDefaultAsync();
            if (latest?.SMA50 is not decimal sma50)
                return null;

            var lastSignal = await _context.Signals
                .Where(s => s.Symbol == symbol && s.Source == ShortSource)
                .OrderByDescending(s => s.CandleTimestamp)
                .ThenByDescending(s => s.Id)
                .FirstOrDefaultAsync();
            if (lastSignal != null && lastSignal.CandleTimestamp >= latest.Timestamp)
                return null;

            var wantShort = latest.Close <= sma50;
            var isShort = lastSignal?.Type == SignalType.Sell;
            if (lastSignal != null && wantShort == isShort)
                return null;

            var type = wantShort ? SignalType.Sell
                : lastSignal == null ? SignalType.Hold
                : SignalType.Buy;

            var signal = new Signal
            {
                Symbol = symbol,
                Type = type,
                Price = latest.Close,
                Confidence = 50,
                Source = ShortSource,
                Reason = wantShort
                    ? $"Paper only: daily close {latest.Close:0.##} is at or below the 50-day SMA {sma50:0.##}. Short (paper)."
                    : $"Paper only: daily close {latest.Close:0.##} is above the 50-day SMA {sma50:0.##}. No short.",
                IsExecuted = true,
                CandleTimestamp = latest.Timestamp,
                ExpiresAt = latest.Timestamp.AddDays(2)
            };

            _context.Signals.Add(signal);
            await _context.SaveChangesAsync();
            return signal;
        }

        public async Task<DailyTrendLedger> GetShortLedgerAsync(string symbol)
        {
            symbol = symbol.Trim().ToUpperInvariant();
            var signals = await _context.Signals
                .Where(s => s.Symbol == symbol && s.Source == ShortSource)
                .OrderBy(s => s.CandleTimestamp)
                .ToListAsync();
            return BuildLedger(symbol, signals, await LatestPriceAsync(symbol), isShort: true);
        }

        private async Task<decimal?> LatestPriceAsync(string symbol)
        {
            var lastPrice = await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == "15m")
                .OrderByDescending(m => m.Timestamp)
                .Select(m => (decimal?)m.Close)
                .FirstOrDefaultAsync();
            return lastPrice ?? await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == Timeframe)
                .OrderByDescending(m => m.Timestamp)
                .Select(m => (decimal?)m.Close)
                .FirstOrDefaultAsync();
        }

        public async Task<DailyTrendLedger> GetLedgerAsync(string symbol)
        {
            symbol = symbol.Trim().ToUpperInvariant();
            var signals = await _context.Signals
                .Where(s => s.Symbol == symbol && s.Source == Source)
                .OrderBy(s => s.CandleTimestamp)
                .ToListAsync();
            var lastPrice = await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == "15m")
                .OrderByDescending(m => m.Timestamp)
                .Select(m => (decimal?)m.Close)
                .FirstOrDefaultAsync();
            lastPrice ??= await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == Timeframe)
                .OrderByDescending(m => m.Timestamp)
                .Select(m => (decimal?)m.Close)
                .FirstOrDefaultAsync();
            return BuildLedger(symbol, signals, lastPrice);
        }

        /// <summary>Pairs Buy then Sell signals into paper trades, net of fees.</summary>
        public static DailyTrendLedger BuildLedger(
            string symbol, IEnumerable<Signal> signals, decimal? currentPrice, bool isShort = false)
        {
            var ledger = new DailyTrendLedger { Symbol = symbol, CurrentPrice = currentPrice, IsShort = isShort };
            var openType = isShort ? SignalType.Sell : SignalType.Buy;
            var closeType = isShort ? SignalType.Buy : SignalType.Sell;
            Func<decimal, decimal, decimal> net = isShort ? ShortNetReturnPercent : NetReturnPercent;
            var ordered = signals.OrderBy(s => s.CandleTimestamp).ToList();
            var first = ordered.FirstOrDefault();
            if (first != null)
            {
                ledger.StartTime = first.CandleTimestamp;
                ledger.StartPrice = first.Price;
                if (currentPrice is > 0m)
                    ledger.BuyAndHoldReturnPercent =
                        NetReturnPercent(first.Price, currentPrice.Value);
            }

            Signal? open = null;
            foreach (var signal in ordered)
            {
                if (signal.Type == openType && open == null)
                {
                    open = signal;
                }
                else if (signal.Type == closeType && open != null)
                {
                    ledger.Trades.Add(new DailyTrendPaperTrade
                    {
                        EntryTime = open.CandleTimestamp,
                        EntryPrice = open.Price,
                        ExitTime = signal.CandleTimestamp,
                        ExitPrice = signal.Price,
                        NetReturnPercent = net(open.Price, signal.Price)
                    });
                    open = null;
                }
            }

            if (open != null)
            {
                ledger.OpenEntryTime = open.CandleTimestamp;
                ledger.OpenEntryPrice = open.Price;
                if (currentPrice is > 0m)
                    ledger.OpenNetReturnPercent =
                        net(open.Price, currentPrice.Value);
            }
            ledger.LastSignal = ordered.LastOrDefault();
            return ledger;
        }

        /// <summary>Short: sell at entry, buy back at exit, 0.05% futures fee each side.</summary>
        public static decimal ShortNetReturnPercent(decimal entry, decimal exit) =>
            entry <= 0m
                ? 0m
                : (entry * (1 - ShortFeeRate) - exit * (1 + ShortFeeRate)) / entry * 100m;

        public static decimal NetReturnPercent(decimal entry, decimal exit) =>
            entry <= 0m
                ? 0m
                : (exit * (1 - FeeRate) / (entry * (1 + FeeRate)) - 1) * 100m;
    }

    public class DailyTrendPaperTrade
    {
        public DateTime EntryTime { get; set; }
        public decimal EntryPrice { get; set; }
        public DateTime ExitTime { get; set; }
        public decimal ExitPrice { get; set; }
        public decimal NetReturnPercent { get; set; }
    }

    public class DailyTrendLedger
    {
        public string Symbol { get; set; } = string.Empty;
        public bool IsShort { get; set; }
        public List<DailyTrendPaperTrade> Trades { get; } = new();
        public Signal? LastSignal { get; set; }
        public DateTime? OpenEntryTime { get; set; }
        public decimal? OpenEntryPrice { get; set; }
        public decimal? OpenNetReturnPercent { get; set; }

        public decimal? CurrentPrice { get; set; }

        /// <summary>First recorded judgement: the paper test's start.</summary>
        public DateTime? StartTime { get; set; }
        public decimal? StartPrice { get; set; }

        /// <summary>Buying at the start price and selling now, net of both fees.</summary>
        public decimal? BuyAndHoldReturnPercent { get; set; }

        public bool IsHolding => OpenEntryPrice.HasValue;
        public int ClosedTrades => Trades.Count;
        public double WinRate => Trades.Count == 0
            ? 0
            : Trades.Count(t => t.NetReturnPercent > 0) * 100.0 / Trades.Count;

        /// <summary>Compounded closed-trade return, as if all-in each time.</summary>
        public decimal CompoundedReturnPercent =>
            (Trades.Aggregate(1m, (acc, t) => acc * (1 + t.NetReturnPercent / 100m)) - 1) * 100m;

        /// <summary>Closed trades compounded with the open trade marked at the current price.</summary>
        public decimal TotalReturnPercent =>
            ((1 + CompoundedReturnPercent / 100m) * (1 + (OpenNetReturnPercent ?? 0m) / 100m) - 1) * 100m;

        /// <summary>Trend-hold total minus buy-and-hold, in percentage points.</summary>
        public decimal? EdgeVsBuyAndHold =>
            BuyAndHoldReturnPercent is decimal bh ? TotalReturnPercent - bh : null;

        public int DaysRunning => StartTime is DateTime start
            ? Math.Max(0, (int)(DateTime.UtcNow - start).TotalDays)
            : 0;
    }
}
