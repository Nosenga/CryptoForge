using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;

namespace TradingBot.Services
{
    /// <summary>
    /// Reports CryptoForge activity to the shared ForgeHub Telegram bot.
    ///
    /// READ ONLY: it reads the Trades and Signals tables and sends messages.
    /// It never places, changes or closes orders and never touches settings,
    /// so trading behaviour is exactly the same with it on or off.
    ///
    /// Token and chat id come only from user-secrets or environment variables
    /// (TradingBot__Telegram__BotToken, TradingBot__Telegram__ChatId), never
    /// appsettings.json. Blank = off. The token is never logged.
    /// </summary>
    public sealed class TelegramReporter
    {
        public const string Tag = "🪙 <b>CryptoForge</b>";
        private int _lastTradeId = -1;
        private int _lastSignalId = -1;
        private HashSet<int> _open = new();

        private static bool IsOpen(TradeStatus s) => s is TradeStatus.Pending or TradeStatus.Executed;

        /// <summary>New messages since the last call. The first call only sets the
        /// starting point, so a restart never replays old trades.</summary>
        public async Task<List<string>> ScanAsync(AppDbContext db, CancellationToken ct = default)
        {
            var messages = new List<string>();
            bool first = _lastTradeId < 0;

            var newTrades = await db.Trades.AsNoTracking()
                .Where(t => t.Id > _lastTradeId).OrderBy(t => t.Id).ToListAsync(ct);
            var watched = _open.ToList();
            var watchedNow = await db.Trades.AsNoTracking()
                .Where(t => watched.Contains(t.Id)).ToListAsync(ct);
            var newSignals = await db.Signals.AsNoTracking()
                .Where(s => s.Id > _lastSignalId && s.Source == DailyTrendHoldService.Source)
                .OrderBy(s => s.Id).ToListAsync(ct);

            foreach (var t in watchedNow.Where(t => !IsOpen(t.Status)))
            {
                messages.Add(Closed(t));
                _open.Remove(t.Id);
            }
            foreach (var t in newTrades)
            {
                _lastTradeId = Math.Max(_lastTradeId, t.Id);
                if (IsOpen(t.Status))
                {
                    _open.Add(t.Id);
                    if (!first) messages.Add(Opened(t));
                }
                else if (!first && t.Status != TradeStatus.Cancelled)
                {
                    messages.Add(Opened(t));
                    messages.Add(Closed(t));
                }
            }
            foreach (var s in newSignals)
            {
                _lastSignalId = Math.Max(_lastSignalId, s.Id);
                if (!first) messages.Add(Paper(s));
            }
            if (first)
            {
                _lastTradeId = Math.Max(_lastTradeId, 0);
                _lastSignalId = Math.Max(_lastSignalId, 0);
            }
            return messages;
        }

        private static string N(decimal? v) => v?.ToString("0.########", CultureInfo.InvariantCulture) ?? "-";
        private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

        public static string Opened(Trade t) =>
            $"{(t.Type == TradeType.Buy ? "🟢" : "🔴")} <b>Opened {t.Type.ToString().ToUpperInvariant()} {E(t.Symbol)}</b>\n" +
            $"<code>Entry {N(t.EntryPrice)}</code>\n<code>SL    {N(t.StopLoss)}</code>\n<code>TP    {N(t.TakeProfit)}</code>\n" +
            $"{N(t.Quantity)} · {E(t.Strategy ?? "manual")} · trade #{t.Id}";

        public static string Closed(Trade t)
        {
            var pnl = t.ProfitLoss ?? 0m;
            var icon = pnl > 0 ? "✅" : pnl < 0 ? "❌" : "➖";
            var why = t.Status switch
            {
                TradeStatus.StopLossHit => "stop loss",
                TradeStatus.TakeProfitHit => "take profit",
                TradeStatus.Cancelled => "cancelled",
                _ => "closed",
            };
            return $"{icon} <b>Closed {t.Type.ToString().ToUpperInvariant()} {E(t.Symbol)}</b> · {why}\n" +
                   $"<code>{N(t.EntryPrice)} → {N(t.ExitPrice)}</code>\n" +
                   $"<b>{pnl.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture)} USDT</b> (fees {N(t.Fees)}) · {E(t.Strategy ?? "manual")} · trade #{t.Id}";
        }

        public static string Paper(Signal s)
        {
            var what = s.Type switch
            {
                SignalType.Buy => "🟢 hold (close above the 50-day average)",
                SignalType.Hold => "⚪ paper test started, in USDT (close below the 50-day average)",
                _ => "⚪ move to USDT (close below the 50-day average)",
            };
            return $"📝 <b>Paper · Daily Trend Hold · {E(s.Symbol)}</b>\n{what}\n<code>Price {N(s.Price)}</code>\nPaper only, no order placed.";
        }
    }

    /// <summary>Runs <see cref="TelegramReporter"/> every 30 seconds and sends what it finds.</summary>
    public sealed class TelegramReporterWorker : BackgroundService
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
        private readonly IServiceProvider _services;
        private readonly ILogger<TelegramReporterWorker> _logger;
        private readonly string _token;
        private readonly string _chatId;
        private readonly TelegramReporter _reporter = new();

        public TelegramReporterWorker(IServiceProvider services, IConfiguration config, ILogger<TelegramReporterWorker> logger)
        {
            _services = services;
            _logger = logger;
            _token = (config["TradingBot:Telegram:BotToken"] ?? "").Trim();
            _chatId = (config["TradingBot:Telegram:ChatId"] ?? "").Trim();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_token.Length == 0 || _chatId.Length == 0)
            {
                _logger.LogInformation("ForgeHub Telegram reports are off (no TradingBot:Telegram secrets).");
                return;
            }
            await SendAsync("▶️ Started. Trades and Daily Trend Hold paper moves will be reported here.", stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    foreach (var m in await _reporter.ScanAsync(db, stoppingToken))
                        await SendAsync(m, stoppingToken);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning("ForgeHub report scan failed: {Error}", ex.Message);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }

        private async Task SendAsync(string html, CancellationToken ct)
        {
            try
            {
                using var res = await Http.PostAsJsonAsync(
                    $"https://api.telegram.org/bot{_token}/sendMessage",
                    new { chat_id = _chatId, text = $"{TelegramReporter.Tag} · {html}", parse_mode = "HTML",
                          disable_web_page_preview = true }, ct);
                if (!res.IsSuccessStatusCode)
                    _logger.LogWarning("Telegram refused a CryptoForge report (HTTP {Code})", (int)res.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                _logger.LogWarning("Telegram unreachable; a CryptoForge report was skipped");
            }
        }
    }
}
