// Controllers/StrategyController.cs
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;
using TradingBot.ViewModels;

namespace TradingBot.Controllers
{
    [Authorize]
    public class StrategyController : Controller
    {
        private readonly AppDbContext _context;

        public StrategyController(AppDbContext context)
        {
            _context = context;
        }

        public async Task<IActionResult> Index()
        {
            var strategies = await _context.Strategies.ToListAsync();
            return View(strategies);
        }

        // Item P7: paper-only Daily Trend Hold results. Read-only page.
        public async Task<IActionResult> PaperTrend(
            [FromServices] DailyTrendHoldService trend,
            [FromServices] IConfiguration configuration)
        {
            var symbols = (configuration
                .GetSection("TradingBot:AllowedSymbols")
                .Get<string[]>() ?? new[] { "BTCUSDT", "ETHUSDT" })
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                .Select(symbol => symbol.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal);
            var ledgers = new List<DailyTrendLedger>();
            var shorts = new List<DailyTrendLedger>();
            foreach (var symbol in symbols)
            {
                ledgers.Add(await trend.GetLedgerAsync(symbol));
                shorts.Add(await trend.GetShortLedgerAsync(symbol));
            }
            ViewData["Shorts"] = shorts;
            return View(ledgers);
        }

        public IActionResult Create() => View();

        [HttpPost]
        public async Task<IActionResult> Create(StrategyViewModel model)
        {
            if (!Enum.IsDefined(model.Type))
                ModelState.AddModelError(nameof(model.Type), "Select a valid strategy type.");

            if (!ModelState.IsValid) return View(model);

            var strategy = new Strategy
            {
                Name = model.Name,
                Description = model.Description,
                Type = model.Type,
                Symbol = model.Symbol,
                StopLossPercent = model.StopLossPercent,
                TakeProfitPercent = model.TakeProfitPercent,
                RiskPerTradePercent = model.RiskPerTradePercent,
                MaxPositionSize = model.MaxPositionSize,
                Parameters = model.Parameters,
                Status = StrategyStatus.Active,
                CreatedAt = DateTime.UtcNow
            };
            _context.Strategies.Add(strategy);
            await _context.SaveChangesAsync();

            TempData["Success"] = $"Strategy '{strategy.Name}' created!";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        public async Task<IActionResult> ToggleStatus(int id)
        {
            var strategy = await _context.Strategies.FindAsync(id);
            if (strategy == null) return NotFound();

            if (strategy.Status == StrategyStatus.Active)
            {
                strategy.Status = StrategyStatus.Paused;
                strategy.PausedBy = StrategyPauseSource.Manual;
            }
            else
            {
                strategy.Status = StrategyStatus.Active;
                strategy.PausedBy = StrategyPauseSource.None;
            }

            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        public async Task<IActionResult> Delete(int id)
        {
            var strategy = await _context.Strategies.FindAsync(id);
            if (strategy == null) return NotFound();

            _context.Strategies.Remove(strategy);
            await _context.SaveChangesAsync();

            TempData["Success"] = $"Strategy '{strategy.Name}' deleted.";
            return RedirectToAction(nameof(Index));
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id)
        {
            var strategy = await _context.Strategies.FindAsync(id);
            if (strategy == null) return NotFound();

            var trades = await _context.Trades
                .Where(t => t.Strategy == strategy.Name)
                .OrderByDescending(t => t.CreatedAt)
                .Take(50)
                .ToListAsync();

            ViewBag.Trades = trades;
            return View(strategy);
        }
    }
}