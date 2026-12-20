using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;

namespace TradingBot.Services
{
    /// <summary>
    /// Item P8: Market Desk. Rule-based "agents" read the market for a symbol from
    /// stored candles (no network calls), and the router decides whether a strategy's
    /// BUY fits that market. Long-only spot: in a downtrend, choppy or wild market no
    /// buy fits. Sells and exits are never blocked. The desk never places orders; it
    /// only lets a buy continue to the existing checks or skips it with a reason.
    /// </summary>
    public class MarketDeskService
    {
        public const decimal TrendingAdx = 25m;
        public const decimal RangingAdx = 20m;
        public const decimal WildAtrMultiple = 1.5m;
        public const int MinVolatilityBars = 48;

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;

        public MarketDeskService(AppDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        /// <summary>On by default in Paper mode, off otherwise, unless set explicitly.</summary>
        public static bool IsEnabled(IConfiguration configuration)
        {
            var configured = configuration["TradingBot:MarketDesk:Enabled"];
            if (bool.TryParse(configured, out var enabled))
                return enabled;
            var mode = configuration["TradingBot:Mode"] ?? "Paper";
            return mode.Equals("Paper", StringComparison.OrdinalIgnoreCase);
        }

        public bool Enabled => IsEnabled(_configuration);

        public async Task<MarketReading> ReadAsync(string symbol)
        {
            symbol = symbol.Trim().ToUpperInvariant();
            var reading = new MarketReading { Symbol = symbol, ReadAt = DateTime.UtcNow };

            var daily = await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == "1d" && m.IsClosed)
                .OrderByDescending(m => m.Timestamp)
                .FirstOrDefaultAsync();
            var hourly = await _context.MarketData
                .Where(m => m.Symbol == symbol && m.Timeframe == "1h" && m.IsClosed)
                .OrderByDescending(m => m.Timestamp)
                .Take(24 * 90)
                .Select(m => new { m.Timestamp, m.Close, m.SMA50, m.ADX, m.ATR })
                .ToListAsync();
            var latest = hourly.FirstOrDefault();

            reading.Price = latest?.Close ?? daily?.Close;
            reading.DailyClose = daily?.Close;
            reading.DailySma50 = daily?.SMA50;
            reading.HourlyClose = latest?.Close;
            reading.HourlySma50 = latest?.SMA50;
            reading.Adx = latest?.ADX;
            if (latest?.ATR is decimal atr && latest.Close > 0)
                reading.AtrPercent = atr / latest.Close * 100m;

            var atrPercents = hourly
                .Where(h => h.ATR is > 0 && h.Close > 0)
                .Select(h => h.ATR!.Value / h.Close * 100m)
                .OrderBy(v => v)
                .ToList();
            if (atrPercents.Count >= MinVolatilityBars)
                reading.AtrPercentMedian = atrPercents[atrPercents.Count / 2];

            var since = DateTime.UtcNow.AddHours(-2);
            var scores = await _context.NewsSentiments
                .Where(n => n.PublishedAt >= since)
                .Select(n => n.Score)
                .ToListAsync();
            if (scores.Count > 0)
                reading.NewsSentiment = scores.Average();
            reading.NewsHeadlines = scores.Count;

            Classify(reading);
            return reading;
        }

        /// <summary>Turns raw numbers into agent readings. Pure, so it can be tested.</summary>
        public static void Classify(MarketReading r)
        {
            // TREND agent: daily close vs 50-day SMA, confirmed by the 1h close vs 1h SMA50.
            if (r.DailyClose is decimal dc && r.DailySma50 is decimal ds)
            {
                var dailyUp = dc > ds;
                var hourlyUp = r.HourlyClose is decimal hc && r.HourlySma50 is decimal hs ? hc > hs : dailyUp;
                r.Trend = dailyUp && hourlyUp ? MarketTrend.Up
                    : !dailyUp && !hourlyUp ? MarketTrend.Down
                    : MarketTrend.Mixed;
                r.TrendReason = $"Daily close {dc:N2} is {(dailyUp ? "above" : "at or below")} its 50-day average {ds:N2}" +
                    (r.HourlyClose is decimal h2 && r.HourlySma50 is decimal s2
                        ? $"; 1h close is {(h2 > s2 ? "above" : "at or below")} the 1h 50-average."
                        : ".");
            }
            else
            {
                r.Trend = MarketTrend.Unknown;
                r.TrendReason = "No daily candles with a 50-day average yet.";
            }

            // REGIME agent: 1h ADX, same thresholds as SignalService.GetMarketRegimeAsync.
            if (r.Adx is decimal adx)
            {
                r.Regime = adx >= TrendingAdx ? MarketRegime.Trending
                    : adx < RangingAdx ? MarketRegime.Ranging
                    : MarketRegime.Choppy;
                r.RegimeReason = $"1h ADX is {adx:0.0} ({r.Regime.ToString().ToLowerInvariant()}: trending from 25, ranging under 20).";
            }
            else
            {
                r.Regime = MarketRegime.Unknown;
                r.RegimeReason = "No closed 1h candle with ADX yet.";
            }

            // VOLATILITY agent: 1h ATR% against its own median over the stored history.
            if (r.AtrPercent is decimal ap && r.AtrPercentMedian is decimal med && med > 0)
            {
                var ratio = ap / med;
                r.Volatility = ratio > WildAtrMultiple ? MarketVolatility.Wild
                    : ratio < 0.7m ? MarketVolatility.Calm
                    : MarketVolatility.Normal;
                r.VolatilityReason = $"1h ATR is {ap:0.00}% of price, {ratio:0.0}x its usual {med:0.00}%.";
            }
            else
            {
                r.Volatility = MarketVolatility.Normal;
                r.VolatilityReason = "Not enough 1h history to judge volatility yet; treated as normal.";
            }

            // NEWS agent: advisory only (there is no headline archive to backtest it).
            r.NewsReason = r.NewsSentiment is double s
                ? $"{r.NewsHeadlines} headlines in the last 2 hours, average tone {s:+0.00;-0.00;0.00}. Advisory only."
                : "No headlines in the last 2 hours. Advisory only.";
        }

        /// <summary>ROUTER: does a BUY from this strategy fit the current market?</summary>
        public static RouteDecision Route(StrategyType type, MarketReading r)
        {
            var name = DisplayName(type);
            var style = StyleOf(type);
            if (style == StrategyStyle.Unknown)
                return RouteDecision.Fit($"{name} is not routed by the desk.");
            if (r.Trend == MarketTrend.Unknown || r.Regime == MarketRegime.Unknown)
                return RouteDecision.Skip($"{name} buy skipped: the desk can't read the market yet ({(r.Trend == MarketTrend.Unknown ? r.TrendReason : r.RegimeReason)})");
            if (r.Trend == MarketTrend.Down)
                return RouteDecision.Skip($"{name} buy skipped: {r.Symbol} is in a downtrend and CryptoForge only buys (long-only spot). {r.TrendReason}");
            if (r.Volatility == MarketVolatility.Wild)
                return RouteDecision.Skip($"{name} buy skipped: volatility is wild. {r.VolatilityReason}");
            if (r.Regime == MarketRegime.Choppy)
                return RouteDecision.Skip($"{name} buy skipped: market is choppy, no strategy fits. {r.RegimeReason}");
            if (style == StrategyStyle.Trend)
            {
                if (r.Regime != MarketRegime.Trending)
                    return RouteDecision.Skip($"{name} buy skipped: {name} trades trends, but the market is ranging. {r.RegimeReason}");
                if (r.Trend != MarketTrend.Up)
                    return RouteDecision.Skip($"{name} buy skipped: trend strategies need daily and 1h trend both up. {r.TrendReason}");
                return RouteDecision.Fit($"{name} fits: uptrend and trending market.");
            }
            if (r.Regime != MarketRegime.Ranging)
                return RouteDecision.Skip($"{name} buy skipped: {name} trades ranges, but the market is trending. {r.RegimeReason}");
            return RouteDecision.Fit($"{name} fits: ranging market, not in a downtrend.");
        }

        /// <summary>
        /// ROUTER for PAPER shorts (mirror of Route): does a SELL signal from this strategy
        /// fit a short? Trend styles need a trending market in a downtrend; range styles need
        /// a ranging market that is not in an uptrend. Paper only: nothing is ever ordered.
        /// </summary>
        public static RouteDecision RouteShort(StrategyType type, MarketReading r)
        {
            var name = DisplayName(type);
            var style = StyleOf(type);
            if (style == StrategyStyle.Unknown)
                return RouteDecision.Skip($"{name} is not routed for shorts.");
            if (r.Trend == MarketTrend.Unknown || r.Regime == MarketRegime.Unknown)
                return RouteDecision.Skip($"{name} paper short skipped: the desk can't read the market yet ({(r.Trend == MarketTrend.Unknown ? r.TrendReason : r.RegimeReason)})");
            if (r.Trend == MarketTrend.Up)
                return RouteDecision.Skip($"{name} paper short skipped: {r.Symbol} is in an uptrend. {r.TrendReason}");
            if (r.Volatility == MarketVolatility.Wild)
                return RouteDecision.Skip($"{name} paper short skipped: volatility is wild. {r.VolatilityReason}");
            if (r.Regime == MarketRegime.Choppy)
                return RouteDecision.Skip($"{name} paper short skipped: market is choppy. {r.RegimeReason}");
            if (style == StrategyStyle.Trend)
            {
                if (r.Regime != MarketRegime.Trending)
                    return RouteDecision.Skip($"{name} paper short skipped: {name} trades trends, but the market is ranging. {r.RegimeReason}");
                if (r.Trend != MarketTrend.Down)
                    return RouteDecision.Skip($"{name} paper short skipped: trend shorts need daily and 1h trend both down. {r.TrendReason}");
                return RouteDecision.Fit($"{name} short fits: downtrend and trending market.");
            }
            if (r.Regime != MarketRegime.Ranging)
                return RouteDecision.Skip($"{name} paper short skipped: {name} trades ranges, but the market is trending. {r.RegimeReason}");
            return RouteDecision.Fit($"{name} short fits: ranging market, not in an uptrend.");
        }

        public static StrategyStyle StyleOf(StrategyType type) => type switch
        {
            StrategyType.MovingAverageCross or StrategyType.MACD or StrategyType.Confluence
                or StrategyType.VolumeBreakout or StrategyType.BollingerBands
                or StrategyType.MomentumBreakout => StrategyStyle.Trend,
            StrategyType.RSI or StrategyType.BollingerReversion or StrategyType.MicroTarget
                or StrategyType.MeanReversion => StrategyStyle.Range,
            _ => StrategyStyle.Unknown
        };

        public static string DisplayName(StrategyType type) => type switch
        {
            StrategyType.MovingAverageCross => "MA Crossover",
            StrategyType.BollingerReversion => "Bollinger Reversion",
            StrategyType.VolumeBreakout => "Volume Breakout",
            StrategyType.MicroTarget => "Micro-Target",
            StrategyType.BollingerBands => "Bollinger Bands",
            StrategyType.MomentumBreakout => "Momentum Breakout",
            StrategyType.MeanReversion => "Mean Reversion",
            _ => type.ToString()
        };
    }

    public enum MarketTrend { Unknown, Up, Mixed, Down }
    public enum MarketRegime { Unknown, Trending, Ranging, Choppy }
    public enum MarketVolatility { Calm, Normal, Wild }
    public enum StrategyStyle { Unknown, Trend, Range }

    public class MarketReading
    {
        public string Symbol { get; set; } = string.Empty;
        public DateTime ReadAt { get; set; }
        public decimal? Price { get; set; }
        public decimal? DailyClose { get; set; }
        public decimal? DailySma50 { get; set; }
        public decimal? HourlyClose { get; set; }
        public decimal? HourlySma50 { get; set; }
        public decimal? Adx { get; set; }
        public decimal? AtrPercent { get; set; }
        public decimal? AtrPercentMedian { get; set; }
        public double? NewsSentiment { get; set; }
        public int NewsHeadlines { get; set; }

        public MarketTrend Trend { get; set; }
        public string TrendReason { get; set; } = string.Empty;
        public MarketRegime Regime { get; set; }
        public string RegimeReason { get; set; } = string.Empty;
        public MarketVolatility Volatility { get; set; }
        public string VolatilityReason { get; set; } = string.Empty;
        public string NewsReason { get; set; } = string.Empty;

        /// <summary>Plain one-line verdict for the page.</summary>
        public string Verdict => Trend == MarketTrend.Unknown || Regime == MarketRegime.Unknown
            ? "Waiting for data"
            : Trend == MarketTrend.Down ? "Downtrend: no buys"
            : Volatility == MarketVolatility.Wild ? "Wild: no buys"
            : Regime == MarketRegime.Choppy ? "Choppy: no buys"
            : Regime == MarketRegime.Trending
                ? (Trend == MarketTrend.Up ? "Uptrend: trend strategies" : "Mixed trend: no buys")
                : "Range: range strategies";
    }

    public class RouteDecision
    {
        public bool Fits { get; private init; }
        public string Reason { get; private init; } = string.Empty;
        public static RouteDecision Fit(string reason) => new() { Fits = true, Reason = reason };
        public static RouteDecision Skip(string reason) => new() { Fits = false, Reason = reason };
    }
}
