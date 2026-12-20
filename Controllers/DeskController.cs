// Item P8: Market Desk page. Read-only: shows the agents' readings, the router's
// verdict per strategy and the log of taken and skipped signals.
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;

namespace TradingBot.Controllers
{
    [Authorize]
    public class DeskController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ISafetyService _safety;
        private readonly ReconciliationGate _gate;

        public DeskController(AppDbContext context, IConfiguration configuration,
            ISafetyService safety, ReconciliationGate gate)
        {
            _context = context;
            _configuration = configuration;
            _safety = safety;
            _gate = gate;
        }

        public async Task<IActionResult> Index()
        {
            var desk = new MarketDeskService(_context, _configuration);
            var symbols = (_configuration.GetSection("TradingBot:AllowedSymbols").Get<string[]>()
                    ?? new[] { "BTCUSDT", "ETHUSDT" })
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var strategies = await _context.Strategies.OrderBy(s => s.Id).ToListAsync();
            var trades = await _context.Trades.AsNoTracking().ToListAsync();

            var model = new DeskViewModel
            {
                Enabled = desk.Enabled,
                Mode = _configuration["TradingBot:Mode"] ?? "Paper",
                KillSwitch = _safety.IsKillSwitchActive,
                Armed = _safety.IsArmed,
                ReconciliationOpen = _gate.IsOpen,
                OpenPositions = trades.Count(t => t.Status == TradeStatus.Executed),
                MaxOpenPositions = _configuration.GetValue<int>("TradingBot:MaxOpenPositions", 10)
            };

            foreach (var symbol in symbols)
            {
                var reading = await desk.ReadAsync(symbol);
                var symbolDesk = new SymbolDesk { Reading = reading };
                foreach (var strategy in strategies.Where(s => s.Symbol == symbol))
                {
                    symbolDesk.Routes.Add((strategy, MarketDeskService.Route(strategy.Type, reading)));
                    symbolDesk.ShortRoutes[strategy.Id] = MarketDeskService.RouteShort(strategy.Type, reading);
                }
                model.Symbols.Add(symbolDesk);
            }

            model.Log = await _context.Signals.AsNoTracking()
                .Where(s => s.Source != DailyTrendHoldService.Source &&
                    s.Source != DailyTrendHoldService.ShortSource &&
                    !s.Source.StartsWith(PaperShortService.SourcePrefix) &&
                    (s.Type == SignalType.Buy || s.Type == SignalType.StrongBuy) && s.IsExecuted)
                .OrderByDescending(s => s.GeneratedAt)
                .Take(60)
                .ToListAsync();

            model.ShortsEnabled = PaperShortService.IsEnabled(_configuration);
            model.Shorts = await new PaperShortService(_context).GetBookAsync();

            foreach (var strategy in strategies)
            {
                var closed = trades.Where(t => t.StrategyId == strategy.Id && t.ProfitLoss.HasValue &&
                    t.Status != TradeStatus.Executed && t.Status != TradeStatus.Pending &&
                    t.Status != TradeStatus.Cancelled && (t.Notes == null || !t.Notes.StartsWith("SHADOW_MODE"))).ToList();
                model.Results.Add(new StrategyResult
                {
                    Strategy = strategy,
                    Style = MarketDeskService.StyleOf(strategy.Type),
                    Closed = closed.Count,
                    Wins = closed.Count(t => t.ProfitLoss > 0),
                    NetPnl = closed.Sum(t => t.ProfitLoss ?? 0m),
                    Open = trades.Count(t => t.StrategyId == strategy.Id && t.Status == TradeStatus.Executed)
                });
            }
            return View(model);
        }
    }

    public class DeskViewModel
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; } = "Paper";
        public bool KillSwitch { get; set; }
        public bool Armed { get; set; }
        public bool ReconciliationOpen { get; set; }
        public int OpenPositions { get; set; }
        public int MaxOpenPositions { get; set; }
        public List<SymbolDesk> Symbols { get; } = new();
        public List<Signal> Log { get; set; } = new();
        public List<StrategyResult> Results { get; } = new();
        public bool ShortsEnabled { get; set; }
        public PaperShortBook Shorts { get; set; } = new();
    }

    public class SymbolDesk
    {
        public MarketReading Reading { get; set; } = new();
        public List<(Strategy Strategy, RouteDecision Decision)> Routes { get; } = new();
        public Dictionary<int, RouteDecision> ShortRoutes { get; } = new();
    }

    public class StrategyResult
    {
        public Strategy Strategy { get; set; } = new();
        public StrategyStyle Style { get; set; }
        public int Closed { get; set; }
        public int Wins { get; set; }
        public decimal NetPnl { get; set; }
        public int Open { get; set; }
    }
}
