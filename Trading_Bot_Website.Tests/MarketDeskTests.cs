using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;
using Xunit;

namespace Trading_Bot_Website.Tests;

// Item P8: Market Desk router (paper only).
public sealed class MarketDeskTests
{
    private static MarketReading Reading(MarketTrend trend, MarketRegime regime,
        MarketVolatility volatility = MarketVolatility.Normal) => new()
    {
        Symbol = "BTCUSDT",
        Trend = trend,
        Regime = regime,
        Volatility = volatility,
        TrendReason = "trend reason",
        RegimeReason = "regime reason",
        VolatilityReason = "volatility reason"
    };

    [Theory]
    [InlineData(StrategyType.MovingAverageCross, true)]
    [InlineData(StrategyType.MACD, true)]
    [InlineData(StrategyType.Confluence, true)]
    [InlineData(StrategyType.VolumeBreakout, true)]
    [InlineData(StrategyType.RSI, false)]
    [InlineData(StrategyType.BollingerReversion, false)]
    [InlineData(StrategyType.MicroTarget, false)]
    public void Uptrend_and_trending_lets_only_trend_strategies_buy(StrategyType type, bool fits)
    {
        var decision = MarketDeskService.Route(type, Reading(MarketTrend.Up, MarketRegime.Trending));
        Assert.Equal(fits, decision.Fits);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Theory]
    [InlineData(StrategyType.RSI, MarketTrend.Up, true)]
    [InlineData(StrategyType.MicroTarget, MarketTrend.Mixed, true)]
    [InlineData(StrategyType.BollingerReversion, MarketTrend.Up, true)]
    [InlineData(StrategyType.MovingAverageCross, MarketTrend.Up, false)]
    [InlineData(StrategyType.RSI, MarketTrend.Down, false)]
    public void Ranging_market_lets_range_strategies_buy_unless_downtrend(
        StrategyType type, MarketTrend trend, bool fits)
    {
        Assert.Equal(fits, MarketDeskService.Route(type, Reading(trend, MarketRegime.Ranging)).Fits);
    }

    [Theory]
    [InlineData(MarketTrend.Down, MarketRegime.Trending, MarketVolatility.Normal, "downtrend")]
    [InlineData(MarketTrend.Up, MarketRegime.Choppy, MarketVolatility.Normal, "choppy")]
    [InlineData(MarketTrend.Up, MarketRegime.Trending, MarketVolatility.Wild, "wild")]
    [InlineData(MarketTrend.Unknown, MarketRegime.Trending, MarketVolatility.Normal, "can't read")]
    [InlineData(MarketTrend.Mixed, MarketRegime.Trending, MarketVolatility.Normal, "both up")]
    public void No_buys_fit_in_bad_markets_and_reason_says_why(
        MarketTrend trend, MarketRegime regime, MarketVolatility volatility, string because)
    {
        var decision = MarketDeskService.Route(
            StrategyType.MovingAverageCross, Reading(trend, regime, volatility));
        Assert.False(decision.Fits);
        Assert.Contains(because, decision.Reason);
    }

    [Fact]
    public void Classify_reads_trend_regime_and_volatility_from_numbers()
    {
        var reading = new MarketReading
        {
            Symbol = "BTCUSDT",
            DailyClose = 110m, DailySma50 = 100m,
            HourlyClose = 105m, HourlySma50 = 104m,
            Adx = 31m,
            AtrPercent = 2.0m, AtrPercentMedian = 1.0m
        };

        MarketDeskService.Classify(reading);

        Assert.Equal(MarketTrend.Up, reading.Trend);
        Assert.Equal(MarketRegime.Trending, reading.Regime);
        Assert.Equal(MarketVolatility.Wild, reading.Volatility);
        Assert.Equal("Wild: no buys", reading.Verdict);
    }

    [Theory]
    [InlineData("Paper", null, true)]
    [InlineData("Live", null, false)]
    [InlineData("Live", "true", true)]
    [InlineData("Paper", "false", false)]
    public void Desk_is_on_by_default_in_paper_only(string mode, string? setting, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TradingBot:Mode"] = mode,
                ["TradingBot:MarketDesk:Enabled"] = setting
            })
            .Build();
        Assert.Equal(expected, MarketDeskService.IsEnabled(configuration));
    }

    [Fact]
    public async Task Auto_trading_skips_a_buy_that_does_not_fit_and_records_why()
    {
        await using var db = await Db.CreateAsync();
        var signal = await SeedRsiBuyAsync(db.Context, adx: 31m);
        var broker = new TradingBotTestHelper.TestBroker();
        var service = TradingBotTestHelper.CreateTradingService(db.Context, broker);

        await service.RunAutoTradingCycleAsync();

        await db.Context.Entry(signal).ReloadAsync();
        Assert.True(signal.IsExecuted);
        Assert.StartsWith("Market Desk: RSI buy skipped", signal.RejectionReason);
        Assert.Equal(0, broker.MarketOrderCalls);
        Assert.Empty(db.Context.Trades);
    }

    [Fact]
    public async Task Auto_trading_lets_a_fitting_buy_through_to_the_normal_checks()
    {
        await using var db = await Db.CreateAsync();
        var signal = await SeedRsiBuyAsync(db.Context, adx: 15m);
        var service = TradingBotTestHelper.CreateTradingService(
            db.Context, new TradingBotTestHelper.TestBroker());

        await service.RunAutoTradingCycleAsync();

        await db.Context.Entry(signal).ReloadAsync();
        Assert.DoesNotContain("Market Desk", signal.RejectionReason ?? string.Empty);
        Assert.Contains("Market Desk: RSI fits", signal.Reason);
    }

    [Fact]
    public async Task Desk_switched_off_keeps_the_old_behaviour()
    {
        await using var db = await Db.CreateAsync();
        var signal = await SeedRsiBuyAsync(db.Context, adx: 31m);
        var service = TradingBotTestHelper.CreateTradingService(
            db.Context, new TradingBotTestHelper.TestBroker(),
            extraSettings: new Dictionary<string, string?> { ["TradingBot:MarketDesk:Enabled"] = "false" });

        await service.RunAutoTradingCycleAsync();

        await db.Context.Entry(signal).ReloadAsync();
        Assert.DoesNotContain("Market Desk", signal.RejectionReason ?? string.Empty);
        Assert.DoesNotContain("Market Desk", signal.Reason ?? string.Empty);
    }

    [Fact]
    public async Task Desk_never_blocks_a_sell_that_closes_an_open_trade()
    {
        await using var db = await Db.CreateAsync();
        var signal = await SeedRsiBuyAsync(db.Context, adx: 31m, type: SignalType.Sell);
        var rsi = await db.Context.Strategies.SingleAsync(s => s.Type == StrategyType.RSI);
        db.Context.Trades.Add(new Trade
        {
            Symbol = "BTCUSDT", Type = TradeType.Buy, Status = TradeStatus.Executed,
            EntryPrice = 50_000m, Quantity = 0.001m, TotalValue = 50m,
            StrategyId = rsi.Id, Strategy = rsi.Name, ExecutedAt = DateTime.UtcNow.AddHours(-1)
        });
        await db.Context.SaveChangesAsync();
        var broker = new TradingBotTestHelper.TestBroker();
        var service = TradingBotTestHelper.CreateTradingService(db.Context, broker);

        await service.RunAutoTradingCycleAsync();

        await db.Context.Entry(signal).ReloadAsync();
        Assert.DoesNotContain("Market Desk", signal.RejectionReason ?? string.Empty);
        Assert.Equal(1, broker.ClosingOrderCalls);
    }

    private static async Task<Signal> SeedRsiBuyAsync(AppDbContext context, decimal adx,
        SignalType type = SignalType.Buy)
    {
        foreach (var strategy in context.Strategies)
        {
            var isRsi = strategy.Type == StrategyType.RSI;
            strategy.Status = isRsi ? StrategyStatus.Active : StrategyStatus.Paused;
            strategy.PausedBy = isRsi ? StrategyPauseSource.None : StrategyPauseSource.Manual;
            if (isRsi) strategy.Symbol = "BTCUSDT";
        }
        var now = DateTime.UtcNow;
        context.MarketData.Add(new MarketData
        {
            Symbol = "BTCUSDT", Timeframe = "1d", Timestamp = now.Date.AddDays(-1),
            Open = 50_000m, High = 50_000m, Low = 50_000m, Close = 50_000m,
            SMA50 = 45_000m, IsClosed = true
        });
        context.MarketData.Add(new MarketData
        {
            Symbol = "BTCUSDT", Timeframe = "1h", Timestamp = now.AddHours(-2),
            Open = 50_000m, High = 50_000m, Low = 50_000m, Close = 50_000m,
            SMA50 = 49_000m, ADX = adx, ATR = 500m, IsClosed = true
        });
        var signal = new Signal
        {
            Symbol = "BTCUSDT", Type = type, Price = 50_000m, Confidence = 70,
            Source = "RSI (15m)", Reason = "RSI oversold",
            GeneratedAt = now, CandleTimestamp = now.AddMinutes(-15),
            ExpiresAt = now.AddMinutes(30)
        };
        context.Signals.Add(signal);
        await context.SaveChangesAsync();
        return signal;
    }

    private sealed class Db : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Context { get; }

        private Db(SqliteConnection connection, AppDbContext context)
        {
            _connection = connection;
            Context = context;
        }

        public static async Task<Db> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection).Options);
            await context.Database.EnsureCreatedAsync();
            return new Db(connection, context);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
