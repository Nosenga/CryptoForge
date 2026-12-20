using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;

namespace TradingBot.Services
{
    /// <summary>
    /// Market Desk PAPER shorts. CryptoForge trades spot and can't short, so a strategy's
    /// SELL signal with no open long can open a paper short when the desk's short router
    /// says it fits. Never talks to the broker and never creates Trades: an open short is a
    /// Signal (Type Sell) and its cover is a Signal (Type Buy), both saved with
    /// IsExecuted = true under a source no StrategyType maps to.
    /// Covers on: stop (entry + strategy SL%), target (entry - strategy TP%), or the
    /// strategy's next BUY signal. Scored at the futures taker fee, funding left out.
    /// </summary>
    public class PaperShortService
    {
        public const string SourcePrefix = "Desk Short (paper): ";
        public const decimal FeeRate = 0.0005m;

        private readonly AppDbContext _context;

        public PaperShortService(AppDbContext context)
        {
            _context = context;
        }

        public static bool IsEnabled(IConfiguration configuration) =>
            configuration.GetValue("TradingBot:PaperShorts:Enabled", true);

        public static string SourceFor(string strategyName) =>
            (SourcePrefix + strategyName).Length <= 100
                ? SourcePrefix + strategyName
                : (SourcePrefix + strategyName)[..100];

        private Task<List<Signal>> AllShortSignalsAsync() => _context.Signals
            .Where(s => s.Source.StartsWith(SourcePrefix))
            .OrderBy(s => s.GeneratedAt).ThenBy(s => s.Id)
            .ToListAsync();

        public async Task<Signal?> GetOpenAsync(string strategyName, string symbol)
        {
            var source = SourceFor(strategyName);
            var last = await _context.Signals
                .Where(s => s.Source == source && s.Symbol == symbol)
                .OrderByDescending(s => s.GeneratedAt).ThenByDescending(s => s.Id)
                .FirstOrDefaultAsync();
            return last?.Type == SignalType.Sell ? last : null;
        }

        /// <summary>Opens a paper short for a sell signal when the short router fits.</summary>
        public async Task<(Signal? Opened, string Reason)> TryOpenAsync(
            Strategy strategy, Signal sell, MarketReading reading)
        {
            var route = MarketDeskService.RouteShort(strategy.Type, reading);
            if (!route.Fits)
                return (null, route.Reason);
            if (await GetOpenAsync(strategy.Name, sell.Symbol) != null)
                return (null, $"{strategy.Name} already has an open paper short.");
            if (sell.Price <= 0m)
                return (null, "No price for the paper short.");

            var entry = sell.Price;
            var shortSignal = new Signal
            {
                Symbol = sell.Symbol,
                Type = SignalType.Sell,
                Price = entry,
                StopLossPrice = entry * (1 + strategy.StopLossPercent / 100m),
                TargetPrice = entry * (1 - strategy.TakeProfitPercent / 100m),
                Confidence = sell.Confidence,
                Source = SourceFor(strategy.Name),
                Reason = Clip($"Paper short opened. {route.Reason}", 500),
                IsExecuted = true,
                GeneratedAt = DateTime.UtcNow,
                CandleTimestamp = sell.CandleTimestamp,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            };
            _context.Signals.Add(shortSignal);
            await _context.SaveChangesAsync();
            return (shortSignal, route.Reason);
        }

        public async Task<Signal?> CoverAsync(string strategyName, string symbol, decimal price, string why)
        {
            var open = await GetOpenAsync(strategyName, symbol);
            if (open == null || price <= 0m) return null;
            var cover = NewCover(open, price, why, DateTime.UtcNow);
            _context.Signals.Add(cover);
            await _context.SaveChangesAsync();
            return cover;
        }

        private static Signal NewCover(Signal open, decimal price, string why, DateTime at) => new()
        {
            Symbol = open.Symbol,
            Type = SignalType.Buy,
            Price = price,
            Confidence = open.Confidence,
            Source = open.Source,
            Reason = Clip($"Paper short covered ({why}): {ShortNetReturnPercent(open.Price, price):+0.00;-0.00}% after fees.", 500),
            IsExecuted = true,
            GeneratedAt = at,
            CandleTimestamp = at,
            ExpiresAt = at
        };

        /// <summary>
        /// Checks every open paper short against closed 15m candles since it opened.
        /// If one candle touches both stop and target, the stop is assumed first.
        /// </summary>
        public async Task<int> MonitorAsync()
        {
            var all = await AllShortSignalsAsync();
            var open = all.GroupBy(s => (s.Source, s.Symbol))
                .Select(g => g.Last())
                .Where(s => s.Type == SignalType.Sell)
                .ToList();
            var covered = 0;
            foreach (var position in open)
            {
                var candles = await _context.MarketData
                    .Where(m => m.Symbol == position.Symbol && m.Timeframe == "15m" &&
                        m.IsClosed && m.CloseTime > position.GeneratedAt)
                    .OrderBy(m => m.Timestamp)
                    .Select(m => new { m.High, m.Low, m.CloseTime })
                    .ToListAsync();
                foreach (var c in candles)
                {
                    if (position.StopLossPrice is decimal stop && c.High >= stop)
                    {
                        _context.Signals.Add(NewCover(position, stop, "stop", c.CloseTime));
                        covered++;
                        break;
                    }
                    if (position.TargetPrice is decimal target && c.Low <= target)
                    {
                        _context.Signals.Add(NewCover(position, target, "target", c.CloseTime));
                        covered++;
                        break;
                    }
                }
            }
            if (covered > 0) await _context.SaveChangesAsync();
            return covered;
        }

        public async Task<PaperShortBook> GetBookAsync()
        {
            var all = await AllShortSignalsAsync();
            var prices = new Dictionary<string, decimal?>();
            foreach (var symbol in all.Select(s => s.Symbol).Distinct())
                prices[symbol] = await _context.MarketData
                    .Where(m => m.Symbol == symbol && m.Timeframe == "15m")
                    .OrderByDescending(m => m.Timestamp)
                    .Select(m => (decimal?)m.Close)
                    .FirstOrDefaultAsync();
            return BuildBook(all, prices);
        }

        public static PaperShortBook BuildBook(IEnumerable<Signal> signals, IReadOnlyDictionary<string, decimal?> prices)
        {
            var book = new PaperShortBook();
            foreach (var g in signals.GroupBy(s => (s.Source, s.Symbol)))
            {
                Signal? open = null;
                foreach (var s in g.OrderBy(x => x.GeneratedAt).ThenBy(x => x.Id))
                {
                    if (s.Type == SignalType.Sell && open == null) open = s;
                    else if (s.Type == SignalType.Buy && open != null)
                    {
                        book.Closed.Add(new PaperShort
                        {
                            Strategy = s.Source[SourcePrefix.Length..], Symbol = s.Symbol,
                            EntryTime = open.GeneratedAt, EntryPrice = open.Price,
                            ExitTime = s.GeneratedAt, ExitPrice = s.Price,
                            NetReturnPercent = ShortNetReturnPercent(open.Price, s.Price),
                            Why = s.Reason
                        });
                        open = null;
                    }
                }
                if (open != null)
                {
                    var now = prices.TryGetValue(open.Symbol, out var p) ? p : null;
                    book.Open.Add(new PaperShort
                    {
                        Strategy = open.Source[SourcePrefix.Length..], Symbol = open.Symbol,
                        EntryTime = open.GeneratedAt, EntryPrice = open.Price,
                        ExitPrice = now, Stop = open.StopLossPrice, Target = open.TargetPrice,
                        NetReturnPercent = now is decimal n ? ShortNetReturnPercent(open.Price, n) : 0m,
                        Why = open.Reason
                    });
                }
            }
            book.Closed.Sort((a, b) => b.ExitTime.GetValueOrDefault().CompareTo(a.ExitTime.GetValueOrDefault()));
            return book;
        }

        public static decimal ShortNetReturnPercent(decimal entry, decimal exit) =>
            entry <= 0m ? 0m : (entry * (1 - FeeRate) - exit * (1 + FeeRate)) / entry * 100m;

        private static string Clip(string text, int max) =>
            text.Length <= max ? text : text[..max];
    }

    public class PaperShort
    {
        public string Strategy { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public DateTime EntryTime { get; set; }
        public decimal EntryPrice { get; set; }
        public DateTime? ExitTime { get; set; }
        public decimal? ExitPrice { get; set; }
        public decimal? Stop { get; set; }
        public decimal? Target { get; set; }
        public decimal NetReturnPercent { get; set; }
        public string? Why { get; set; }
    }

    public class PaperShortBook
    {
        public List<PaperShort> Open { get; } = new();
        public List<PaperShort> Closed { get; } = new();
        public decimal ClosedSumPercent => Closed.Sum(c => c.NetReturnPercent);
        public double WinRate => Closed.Count == 0 ? 0 : Closed.Count(c => c.NetReturnPercent > 0) * 100.0 / Closed.Count;
    }
}
