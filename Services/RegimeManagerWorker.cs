using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Models;

namespace TradingBot.Services
{
    public class RegimeManagerWorker : BackgroundService
    {
        private static readonly string[] Symbols = { "BTCUSDT", "ETHUSDT" };
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<RegimeManagerWorker> _logger;

        public RegimeManagerWorker(
            IServiceProvider serviceProvider,
            ILogger<RegimeManagerWorker> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(
            CancellationToken stoppingToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            _logger.LogInformation("RegimeManagerWorker started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                using (var scope = _serviceProvider.CreateScope())
                {
                    // Item P8: the Market Desk routes per signal instead, so strategies
                    // stay Active and every skip is logged with a reason.
                    if (MarketDeskService.IsEnabled(
                            scope.ServiceProvider.GetRequiredService<IConfiguration>()))
                    {
                        try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
                        catch (OperationCanceledException) { return; }
                        continue;
                    }

                    var signalService = scope.ServiceProvider
                        .GetRequiredService<ISignalService>();
                    var context = scope.ServiceProvider
                        .GetRequiredService<AppDbContext>();

                    foreach (var symbol in Symbols)
                    {
                        try
                        {
                            await UpdateStrategiesAsync(
                                symbol, signalService, context, stoppingToken);
                        }
                        catch (OperationCanceledException)
                            when (stoppingToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception exception)
                        {
                            _logger.LogError(
                                exception,
                                "Failed to update strategies for {Symbol} market regime.",
                                symbol);
                        }
                    }
                }

                try
                {
                    await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        private async Task UpdateStrategiesAsync(
            string symbol,
            ISignalService signalService,
            AppDbContext context,
            CancellationToken cancellationToken)
        {
            string regime;
            try
            {
                regime = await signalService.GetMarketRegimeAsync(symbol);
            }
            catch (InvalidOperationException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Market regime for {Symbol} is not ready yet; skipping strategy update.",
                    symbol);
                return;
            }

            if (regime != "Trending" && regime != "Ranging")
                return;

            var isTrending = regime == "Trending";
            var strategies = await context.Strategies
                .Where(strategy =>
                    strategy.Symbol == symbol &&
                    (strategy.Type == StrategyType.MovingAverageCross ||
                     strategy.Type == StrategyType.MACD ||
                     strategy.Type == StrategyType.RSI ||
                     strategy.Type == StrategyType.BollingerBands ||
                     strategy.Type == StrategyType.BollingerReversion))
                .ToListAsync(cancellationToken);

            var changed = false;
            foreach (var strategy in strategies)
            {
                var targetStatus = strategy.Type switch
                {
                    StrategyType.MovingAverageCross or StrategyType.MACD =>
                        isTrending
                            ? StrategyStatus.Active
                            : StrategyStatus.Paused,
                    StrategyType.BollingerBands =>
                        isTrending
                            ? StrategyStatus.Active
                            : StrategyStatus.Paused,
                    StrategyType.RSI or StrategyType.BollingerReversion =>
                        isTrending
                            ? StrategyStatus.Paused
                            : StrategyStatus.Active,
                    _ => strategy.Status
                };

                if (strategy.PausedBy == StrategyPauseSource.Manual)
                    continue;

                var shouldPause =
                    strategy.Status == StrategyStatus.Active &&
                    targetStatus == StrategyStatus.Paused;
                var shouldResume =
                    strategy.Status == StrategyStatus.Paused &&
                    strategy.PausedBy == StrategyPauseSource.Regime &&
                    targetStatus == StrategyStatus.Active;
                if (!shouldPause && !shouldResume)
                    continue;

                strategy.Status = targetStatus;
                strategy.PausedBy = shouldPause
                    ? StrategyPauseSource.Regime
                    : StrategyPauseSource.None;

                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                    changed = true;
                }
                catch (DbUpdateConcurrencyException exception)
                {
                    context.Entry(strategy).State = EntityState.Detached;
                    _logger.LogWarning(
                        exception,
                        "Strategy #{StrategyId} changed concurrently; skipping its regime update.",
                        strategy.Id);
                }
            }

            if (changed)
            {
                _logger.LogWarning(
                    "[REGIME SHIFT] Market is now {Regime}. Auto-switching strategies.",
                    regime);
            }
        }
    }
}
