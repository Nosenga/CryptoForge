using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;
using Xunit;

namespace Trading_Bot_Website.Tests;

// Paper shorts: Market Desk + Daily Trend Short. Paper only, never orders.
public sealed class PaperShortTests
{
    private static readonly DateTime Day1 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static MarketReading Reading(MarketTrend trend, MarketRegime regime,
        MarketVolatility volatility = MarketVolatility.Normal) => new()
    {
        Symbol = "BTCUSDT", Trend = trend, Regime = regime, Volatility = volatility,
        TrendReason = "t", RegimeReason = "r", VolatilityReason = "v"
    };

    [Theory]
    [InlineData(StrategyType.MovingAverageCross, MarketTrend.Down, MarketRegime.Trending, true)]
    [InlineData(StrategyType.MovingAverageCross, MarketTrend.Mixed, MarketRegime.Trending, false)]
    [InlineData(StrategyType.MovingAverageCross, MarketTrend.Down, MarketRegime.Ranging, false)]
    [InlineData(StrategyType.RSI, MarketTrend.Down, MarketRegime.Ranging, true)]
    [InlineData(StrategyType.RSI, MarketTrend.Mixed, MarketRegime.Ranging, true)]
    [InlineData(StrategyType.RSI, MarketTrend.Up, MarketRegime.Ranging, false)]
    [InlineData(StrategyType.RSI, MarketTrend.Down, MarketRegime.Trending, false)]
    [InlineData(StrategyType.MACD, MarketTrend.Down, MarketRegime.Choppy, false)]
    [InlineData(StrategyType.MACD, MarketTrend.Unknown, MarketRegime.Trending, false)]
    public void Short_router_mirrors_the_buy_router(StrategyType type, MarketTrend trend,
        MarketRegime regime, bool fits) =>
        Assert.Equal(fits, MarketDeskService.RouteShort(type, Reading(trend, regime)).Fits);

    [Fact]
    public void Short_router_skips_wild_volatility() =>
        Assert.False(MarketDeskService.RouteShort(StrategyType.MACD,
            Reading(MarketTrend.Down, MarketRegime.Trending, MarketVolatility.Wild)).Fits);

    [Fact]
    public void Short_return_is_entry_minus_exit_after_futures_fees()
    {
        // 100 -> 90: 10% gain less 0.05% on each side.
        Assert.Equal(9.905m, PaperShortService.ShortNetReturnPercent(100m, 90m));
        Assert.Equal(-10.105m, PaperShortService.ShortNetReturnPercent(100m, 110m));
        Assert.Equal(9.905m, DailyTrendHoldService.ShortNetReturnPercent(100m, 90m));
    }

    [Fact]
    public async Task Daily_trend_short_opens_below_sma_and_covers_above()
    {
        await using var db = await Db.CreateAsync();
        var service = new DailyTrendHoldService(db.Context);
        AddDaily(db.Context, Day1, 90m, 100m);
        var open = await service.EvaluateShortAsync("btcusdt");
        Assert.Equal(SignalType.Sell, open!.Type);
        Assert.Equal(DailyTrendHoldService.ShortSource, open.Source);
        Assert.True(open.IsExecuted);

        AddDaily(db.Context, Day1.AddDays(1), 95m, 100m);
        Assert.Null(await service.EvaluateShortAsync("BTCUSDT"));
        AddDaily(db.Context, Day1.AddDays(2), 105m, 100m);
        var cover = await service.EvaluateShortAsync("BTCUSDT");
        Assert.Equal(SignalType.Buy, cover!.Type);

        var ledger = await service.GetShortLedgerAsync("BTCUSDT");
        Assert.True(ledger.IsShort);
        Assert.Single(ledger.Trades);
        Assert.True(ledger.Trades[0].NetReturnPercent < 0m); // shorted 90, covered 105
        Assert.False(ledger.IsHolding);
        // The long ledger is untouched by short signals.
        Assert.Empty((await service.GetLedgerAsync("BTCUSDT")).Trades);
    }

    [Fact]
    public async Task Daily_trend_short_first_check_in_uptrend_is_a_flat_start_marker()
    {
        await using var db = await Db.CreateAsync();
        var service = new DailyTrendHoldService(db.Context);
        AddDaily(db.Context, Day1, 110m, 100m);
        Assert.Equal(SignalType.Hold, (await service.EvaluateShortAsync("BTCUSDT"))!.Type);
    }

    [Fact]
    public void Short_ledger_marks_an_open_short_to_market()
    {
        var signals = new[]
        {
            new Signal { Symbol = "BTCUSDT", Type = SignalType.Sell, Price = 100m, CandleTimestamp = Day1 }
        };
        var ledger = DailyTrendHoldService.BuildLedger("BTCUSDT", signals, 80m, isShort: true);
        Assert.True(ledger.IsHolding);
        Assert.Equal(PaperShortService.ShortNetReturnPercent(100m, 80m), ledger.OpenNetReturnPercent);
    }

    [Fact]
    public async Task Desk_short_opens_once_and_is_covered_at_its_stop()
    {
        await using var db = await Db.CreateAsync();
        var strategy = new Strategy { Name = "MACD Crossover", Type = StrategyType.MACD,
            Symbol = "BTCUSDT", StopLossPercent = 2m, TakeProfitPercent = 5m };
        var service = new PaperShortService(db.Context);
        var sell = new Signal { Symbol = "BTCUSDT", Type = SignalType.Sell, Price = 100m };
        var down = Reading(MarketTrend.Down, MarketRegime.Trending);

        var (opened, _) = await service.TryOpenAsync(strategy, sell, down);
        Assert.NotNull(opened);
        Assert.Equal(102m, opened!.StopLossPrice);
        Assert.Equal(95m, opened.TargetPrice);
        Assert.True(opened.IsExecuted);
        Assert.Null((await service.TryOpenAsync(strategy, sell, down)).Opened);

        db.Context.MarketData.Add(new MarketData { Symbol = "BTCUSDT", Timeframe = "15m",
            Timestamp = DateTime.UtcNow.AddMinutes(1), CloseTime = DateTime.UtcNow.AddMinutes(16),
            Open = 100m, High = 103m, Low = 99m, Close = 101m, IsClosed = true });
        await db.Context.SaveChangesAsync();

        Assert.Equal(1, await service.MonitorAsync());
        var book = await service.GetBookAsync();
        Assert.Empty(book.Open);
        Assert.Single(book.Closed);
        Assert.Equal(102m, book.Closed[0].ExitPrice);
        Assert.Equal("MACD Crossover", book.Closed[0].Strategy);
        Assert.Equal(0, await service.MonitorAsync());
    }

    [Fact]
    public async Task Desk_short_is_refused_in_an_uptrend_and_covered_by_a_buy()
    {
        await using var db = await Db.CreateAsync();
        var strategy = new Strategy { Name = "RSI", Type = StrategyType.RSI, Symbol = "BTCUSDT",
            StopLossPercent = 3m, TakeProfitPercent = 6m };
        var service = new PaperShortService(db.Context);
        var sell = new Signal { Symbol = "BTCUSDT", Type = SignalType.Sell, Price = 100m };

        Assert.Null((await service.TryOpenAsync(strategy, sell, Reading(MarketTrend.Up, MarketRegime.Ranging))).Opened);
        Assert.NotNull((await service.TryOpenAsync(strategy, sell, Reading(MarketTrend.Down, MarketRegime.Ranging))).Opened);
        var cover = await service.CoverAsync("RSI", "BTCUSDT", 97m, "buy signal");
        Assert.Equal(SignalType.Buy, cover!.Type);
        Assert.Null(await service.GetOpenAsync("RSI", "BTCUSDT"));
    }

    [Fact]
    public async Task Auto_trading_turns_a_sell_without_a_long_into_a_paper_short_without_orders()
    {
        await using var db = await Db.CreateAsync();
        var signal = await SeedAsync(db.Context, SignalType.Sell, dailyClose: 40_000m);
        var broker = new TradingBotTestHelper.TestBroker();
        var service = TradingBotTestHelper.CreateTradingService(db.Context, broker);

        await service.RunAutoTradingCycleAsync();

        await db.Context.Entry(signal).ReloadAsync();
        Assert.Contains("Paper short", signal.Reason);
        Assert.Equal(0, broker.MarketOrderCalls);
        Assert.Equal(0, broker.ClosingOrderCalls);
        Assert.Empty(db.Context.Trades);
        var open = await new PaperShortService(db.Context).GetOpenAsync("MACD Crossover", "BTCUSDT");
        Assert.NotNull(open);
    }

    [Fact]
    public async Task Paper_shorts_switched_off_add_nothing()
    {
        await using var db = await Db.CreateAsync();
        await SeedAsync(db.Context, SignalType.Sell, dailyClose: 40_000m);
        var service = TradingBotTestHelper.CreateTradingService(db.Context,
            new TradingBotTestHelper.TestBroker(),
            extraSettings: new Dictionary<string, string?> { ["TradingBot:PaperShorts:Enabled"] = "false" });

        await service.RunAutoTradingCycleAsync();

        Assert.False(await db.Context.Signals.AnyAsync(s => s.Source.StartsWith(PaperShortService.SourcePrefix)));
    }

    private static async Task<Signal> SeedAsync(AppDbContext context, SignalType type, decimal dailyClose)
    {
        foreach (var strategy in context.Strategies)
        {
            var isMacd = strategy.Type == StrategyType.MACD;
            strategy.Status = isMacd ? StrategyStatus.Active : StrategyStatus.Paused;
            strategy.PausedBy = isMacd ? StrategyPauseSource.None : StrategyPauseSource.Manual;
            if (isMacd) { strategy.Symbol = "BTCUSDT"; strategy.Name = "MACD Crossover"; }
        }
        var now = DateTime.UtcNow;
        context.MarketData.Add(new MarketData { Symbol = "BTCUSDT", Timeframe = "1d",
            Timestamp = now.Date.AddDays(-1), Open = dailyClose, High = dailyClose, Low = dailyClose,
            Close = dailyClose, SMA50 = 45_000m, IsClosed = true });
        context.MarketData.Add(new MarketData { Symbol = "BTCUSDT", Timeframe = "1h",
            Timestamp = now.AddHours(-2), Open = 40_000m, High = 40_000m, Low = 40_000m, Close = 40_000m,
            SMA50 = 42_000m, ADX = 31m, ATR = 400m, IsClosed = true });
        var signal = new Signal { Symbol = "BTCUSDT", Type = type, Price = 40_000m, Confidence = 70,
            Source = "MACD (15m)", Reason = "MACD cross down",
            GeneratedAt = now, CandleTimestamp = now.AddMinutes(-15), ExpiresAt = now.AddMinutes(30) };
        context.Signals.Add(signal);
        await context.SaveChangesAsync();
        return signal;
    }

    private static void AddDaily(AppDbContext context, DateTime timestamp, decimal close, decimal sma50)
    {
        context.MarketData.Add(new MarketData { Symbol = "BTCUSDT", Timeframe = "1d", Timestamp = timestamp,
            Open = close, High = close, Low = close, Close = close, SMA50 = sma50, IsClosed = true });
        context.SaveChanges();
    }

    private sealed class Db : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Context { get; }
        private Db(SqliteConnection c, AppDbContext ctx) { _connection = c; Context = ctx; }
        public static async Task<Db> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            await context.Database.EnsureCreatedAsync();
            return new Db(connection, context);
        }
        public async ValueTask DisposeAsync() { await Context.DisposeAsync(); await _connection.DisposeAsync(); }
    }
}
