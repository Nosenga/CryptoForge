using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;
using Xunit;

namespace Trading_Bot_Website.Tests;

// Item P7: Daily Trend Hold is paper only.
public sealed class DailyTrendHoldTests
{
    private static readonly DateTime Day1 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Close_above_sma50_records_paper_buy_that_is_already_processed()
    {
        await using var db = await Db.CreateAsync();
        AddDaily(db.Context, Day1, close: 110m, sma50: 100m);

        var signal = await new DailyTrendHoldService(db.Context).EvaluateAsync("btcusdt");

        Assert.NotNull(signal);
        Assert.Equal(SignalType.Buy, signal!.Type);
        Assert.Equal(DailyTrendHoldService.Source, signal.Source);
        Assert.Equal("BTCUSDT", signal.Symbol);
        Assert.Equal(110m, signal.Price);
        Assert.Equal(Day1, signal.CandleTimestamp);
        Assert.True(signal.IsExecuted);
    }

    [Fact]
    public async Task Same_candle_or_same_state_records_nothing_new()
    {
        await using var db = await Db.CreateAsync();
        var service = new DailyTrendHoldService(db.Context);
        AddDaily(db.Context, Day1, 110m, 100m);
        Assert.NotNull(await service.EvaluateAsync("BTCUSDT"));

        Assert.Null(await service.EvaluateAsync("BTCUSDT"));
        AddDaily(db.Context, Day1.AddDays(1), 120m, 101m);
        Assert.Null(await service.EvaluateAsync("BTCUSDT"));
        Assert.Equal(1, await db.Context.Signals.CountAsync());
    }

    [Fact]
    public async Task Close_at_or_below_sma50_after_buy_records_paper_sell()
    {
        await using var db = await Db.CreateAsync();
        var service = new DailyTrendHoldService(db.Context);
        AddDaily(db.Context, Day1, 110m, 100m);
        await service.EvaluateAsync("BTCUSDT");
        AddDaily(db.Context, Day1.AddDays(1), 100m, 100m);

        var signal = await service.EvaluateAsync("BTCUSDT");

        Assert.NotNull(signal);
        Assert.Equal(SignalType.Sell, signal!.Type);
        Assert.True(signal.IsExecuted);
    }

    [Fact]
    public async Task First_judgement_out_of_trend_records_hold_start_marker_once()
    {
        await using var db = await Db.CreateAsync();
        var service = new DailyTrendHoldService(db.Context);
        AddDaily(db.Context, Day1, 90m, 100m);

        var start = await service.EvaluateAsync("BTCUSDT");

        Assert.NotNull(start);
        Assert.Equal(SignalType.Hold, start!.Type);
        Assert.True(start.IsExecuted);
        AddDaily(db.Context, Day1.AddDays(1), 95m, 100m);
        Assert.Null(await service.EvaluateAsync("BTCUSDT"));
        AddDaily(db.Context, Day1.AddDays(2), 105m, 100m);
        Assert.Equal(SignalType.Buy, (await service.EvaluateAsync("BTCUSDT"))!.Type);
    }

    [Fact]
    public void Ledger_compares_trend_hold_with_buy_and_hold_from_first_judgement()
    {
        var signals = new[]
        {
            Paper(SignalType.Hold, 100m, Day1),
            Paper(SignalType.Buy, 120m, Day1.AddDays(3)),
            Paper(SignalType.Sell, 150m, Day1.AddDays(8))
        };

        var ledger = DailyTrendHoldService.BuildLedger("BTCUSDT", signals, 90m);

        Assert.Equal(Day1, ledger.StartTime);
        Assert.Equal(100m, ledger.StartPrice);
        Assert.Equal(DailyTrendHoldService.NetReturnPercent(100m, 90m), ledger.BuyAndHoldReturnPercent);
        Assert.Equal(DailyTrendHoldService.NetReturnPercent(120m, 150m), ledger.TotalReturnPercent);
        Assert.True(ledger.EdgeVsBuyAndHold > 30m);
        Assert.False(ledger.IsHolding);
    }

    [Fact]
    public void Ledger_total_includes_open_trade_at_current_price()
    {
        var signals = new[] { Paper(SignalType.Buy, 100m, Day1) };

        var ledger = DailyTrendHoldService.BuildLedger("BTCUSDT", signals, 110m);

        Assert.Equal(ledger.OpenNetReturnPercent, ledger.TotalReturnPercent);
        Assert.Equal(ledger.BuyAndHoldReturnPercent, ledger.TotalReturnPercent);
        Assert.Equal(0m, ledger.EdgeVsBuyAndHold);
    }

    [Fact]
    public async Task Unclosed_and_other_timeframe_candles_are_ignored()
    {
        await using var db = await Db.CreateAsync();
        AddDaily(db.Context, Day1, 110m, 100m, isClosed: false);
        AddDaily(db.Context, Day1, 110m, 100m, timeframe: "1h");

        Assert.Null(await new DailyTrendHoldService(db.Context).EvaluateAsync("BTCUSDT"));
    }

    [Fact]
    public void Ledger_pairs_buy_and_sell_net_of_fees_and_marks_open_position()
    {
        var signals = new[]
        {
            Paper(SignalType.Buy, 100m, Day1),
            Paper(SignalType.Sell, 110m, Day1.AddDays(5)),
            Paper(SignalType.Buy, 200m, Day1.AddDays(9))
        };

        var ledger = DailyTrendHoldService.BuildLedger("BTCUSDT", signals, 190m);

        var trade = Assert.Single(ledger.Trades);
        var expected = (110m * 0.999m / (100m * 1.001m) - 1) * 100m;
        Assert.Equal(expected, trade.NetReturnPercent);
        Assert.Equal(100.0, ledger.WinRate);
        Assert.True(ledger.IsHolding);
        Assert.Equal(200m, ledger.OpenEntryPrice);
        Assert.True(ledger.OpenNetReturnPercent < 0);
    }

    [Fact]
    public async Task Auto_trading_never_acts_on_paper_signals_even_if_unprocessed()
    {
        await using var db = await Db.CreateAsync();
        foreach (var strategy in db.Context.Strategies)
        {
            strategy.Status = StrategyStatus.Active;
            strategy.PausedBy = StrategyPauseSource.None;
        }
        var signal = Paper(SignalType.Buy, 50_000m, DateTime.UtcNow.AddMinutes(-1));
        signal.IsExecuted = false;
        signal.ExpiresAt = DateTime.UtcNow.AddHours(1);
        db.Context.Signals.Add(signal);
        await db.Context.SaveChangesAsync();
        var broker = new TradingBotTestHelper.TestBroker
        {
            CurrentPrice = 50_000m,
            MarketOrderFill = new TradeFill("paper", 0.001m, 50_000m, 0m, "USDT")
        };
        var service = TradingBotTestHelper.CreateTradingService(
            db.Context, broker, microTargetEnabled: true);

        var actions = await service.RunAutoTradingCycleAsync();

        Assert.Equal(0, actions);
        Assert.Equal(0, broker.MarketOrderCalls);
        Assert.Equal(0, broker.OcoCalls);
        Assert.Empty(db.Context.Trades);
    }

    private static Signal Paper(SignalType type, decimal price, DateTime candle) => new()
    {
        Symbol = "BTCUSDT",
        Type = type,
        Price = price,
        Source = DailyTrendHoldService.Source,
        IsExecuted = true,
        CandleTimestamp = candle
    };

    private static void AddDaily(AppDbContext context, DateTime timestamp,
        decimal close, decimal sma50, bool isClosed = true, string timeframe = "1d")
    {
        context.MarketData.Add(new MarketData
        {
            Symbol = "BTCUSDT",
            Timeframe = timeframe,
            Timestamp = timestamp,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            SMA50 = sma50,
            IsClosed = isClosed
        });
        context.SaveChanges();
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
