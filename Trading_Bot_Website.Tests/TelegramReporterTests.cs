using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;
using Xunit;

namespace Trading_Bot_Website.Tests;

// ForgeHub reports are read-only: they only turn table changes into messages.
public sealed class TelegramReporterTests
{
    [Fact]
    public async Task First_scan_sets_start_point_then_reports_opens_closes_and_paper_moves()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();

        db.Trades.Add(new Trade { Symbol = "BTCUSDT", Type = TradeType.Buy, EntryPrice = 1, Quantity = 1, Status = TradeStatus.Closed });
        var open = new Trade { Symbol = "ETHUSDT", Type = TradeType.Buy, EntryPrice = 2, Quantity = 1, Status = TradeStatus.Executed };
        db.Trades.Add(open);
        await db.SaveChangesAsync();

        var r = new TelegramReporter();
        Assert.Empty(await r.ScanAsync(db));                 // nothing replayed after a restart

        open.Status = TradeStatus.TakeProfitHit;
        open.ExitPrice = 2.5m;
        open.ProfitLoss = 0.5m;
        db.Trades.Add(new Trade { Symbol = "BTCUSDT", Type = TradeType.Buy, EntryPrice = 3, Quantity = 1, Status = TradeStatus.Executed, Strategy = "<x>" });
        db.Signals.Add(new Signal { Symbol = "BTCUSDT", Type = SignalType.Buy, Price = 100, Source = DailyTrendHoldService.Source });
        db.Signals.Add(new Signal { Symbol = "BTCUSDT", Type = SignalType.Buy, Price = 100, Source = "Other" });
        await db.SaveChangesAsync();

        var m = await r.ScanAsync(db);
        Assert.Equal(3, m.Count);
        Assert.Contains(m, x => x.Contains("Closed BUY ETHUSDT") && x.Contains("take profit") && x.Contains("+0.50 USDT"));
        Assert.Contains(m, x => x.Contains("Opened BUY BTCUSDT") && x.Contains("&lt;x&gt;"));
        Assert.Contains(m, x => x.Contains("Paper · Daily Trend Hold") && x.Contains("no order placed"));

        Assert.Empty(await r.ScanAsync(db));                 // each event once
        await conn.DisposeAsync();
    }
}
