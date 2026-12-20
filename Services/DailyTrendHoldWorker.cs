namespace TradingBot.Services
{
    /// <summary>
    /// Item P7: refreshes daily candles once an hour and records paper-only
    /// Daily Trend Hold signals. Never places orders. Turn off with
    /// TradingBot:DailyTrendHold:Enabled = false.
    /// </summary>
    public class DailyTrendHoldWorker : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IConfiguration _configuration;
        private readonly ILogger<DailyTrendHoldWorker> _logger;

        public DailyTrendHoldWorker(
            IServiceProvider serviceProvider,
            IConfiguration configuration,
            ILogger<DailyTrendHoldWorker> logger)
        {
            _serviceProvider = serviceProvider;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_configuration.GetValue("TradingBot:DailyTrendHold:Enabled", true))
            {
                _logger.LogInformation("Daily Trend Hold (paper) is disabled.");
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var symbols = (_configuration
                .GetSection("TradingBot:AllowedSymbols")
                .Get<string[]>() ?? new[] { "BTCUSDT", "ETHUSDT" })
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                .Select(symbol => symbol.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var symbol in symbols)
                {
                    try
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var market = scope.ServiceProvider
                            .GetRequiredService<IMarketDataService>();
                        var trend = scope.ServiceProvider
                            .GetRequiredService<DailyTrendHoldService>();

                        // 100 daily candles: enough for the 50-day SMA.
                        await market.RefreshRecentCandlesAsync(
                            symbol, DailyTrendHoldService.Timeframe, 100);
                        var signal = await trend.EvaluateAsync(symbol);
                        if (_configuration.GetValue("TradingBot:DailyTrendShort:Enabled", true))
                        {
                            var shortSignal = await trend.EvaluateShortAsync(symbol);
                            if (shortSignal != null)
                                _logger.LogInformation(
                                    "Daily Trend Short (paper) {Type} {Symbol} at {Price}",
                                    shortSignal.Type, symbol, shortSignal.Price);
                        }
                        if (signal != null)
                        {
                            _logger.LogInformation(
                                "Daily Trend Hold (paper) {Type} {Symbol} at {Price}",
                                signal.Type, symbol, signal.Price);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Daily Trend Hold (paper) skipped {Symbol} this cycle",
                            symbol);
                    }
                }

                try
                {
                    await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
