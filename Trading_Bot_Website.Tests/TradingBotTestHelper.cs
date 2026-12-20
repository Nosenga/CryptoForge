using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingBot.Core.Interfaces;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Services;

namespace Trading_Bot_Website.Tests;

internal static class TradingBotTestHelper
{
    internal static TradingBotService CreateTradingService(
        AppDbContext context,
        TestBroker broker,
        TestSafetyService? safety = null,
        string[]? allowedSymbols = null,
        bool microTargetEnabled = false,
        decimal? microTargetProfitPercent = null,
        int? microTargetMaxDailyTrades = null,
        decimal? microTargetMaxDriftPercent = null,
        IDictionary<string, string?>? extraSettings = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["TradingBot:MaxPositionSize"] = "1000",
            ["TradingBot:MaxOpenPositions"] = "10",
            ["TradingBot:MicroTargetMode:Enabled"] =
                microTargetEnabled.ToString()
        };
        if (microTargetProfitPercent.HasValue)
            settings["TradingBot:MicroTargetMode:TargetProfitPercent"] =
                microTargetProfitPercent.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
        if (microTargetMaxDailyTrades.HasValue)
            settings["TradingBot:MicroTargetMode:MaxDailyTrades"] =
                microTargetMaxDailyTrades.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
        if (microTargetMaxDriftPercent.HasValue)
            settings["TradingBot:MicroTargetMode:MaxDriftPercent"] =
                microTargetMaxDriftPercent.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
        if (allowedSymbols is not null)
        {
            for (var index = 0; index < allowedSymbols.Length; index++)
                settings[$"TradingBot:AllowedSymbols:{index}"] = allowedSymbols[index];
        }

        if (extraSettings is not null)
            foreach (var (key, value) in extraSettings)
                settings[key] = value;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        return new TradingBotService(
            context,
            new TestMarketDataService(),
            broker,
            configuration,
            NullLogger<TradingBotService>.Instance,
            safety ?? new TestSafetyService { IsArmed = true });
    }

    internal sealed class TestBroker : IBrokerClient
    {
        public Exception? MarketOrderException { get; init; }
        public decimal CurrentPrice { get; init; } = 50_000m;
        public Func<string, Task<decimal>>? CurrentPriceCallback { get; init; }
        public TradeFill? MarketOrderFill { get; init; }
        public TradeFill? ClosingOrderFill { get; init; }
        public int MarketOrderCalls { get; private set; }
        public int ClosingOrderCalls { get; private set; }
        public string? LastClientOrderId { get; private set; }
        public decimal? LastClosingQuantity { get; private set; }
        public string? OcoOrderId { get; init; }
        public bool NormalizeOcoPricesToCents { get; init; }
        public decimal? LastOcoStopPrice { get; private set; }
        public decimal? LastOcoLimitPrice { get; private set; }
        public OcoCancellationStatus OcoCancellationOutcome { get; init; } =
            OcoCancellationStatus.Cancelled;
        public string? OcoCancellationReason { get; init; }
        public string? LastCancelledOcoId { get; private set; }
        public int SyncOpenTradesCalls { get; private set; }
        public Func<AppDbContext, Task>? SyncOpenTradesAction { get; init; }
        public List<string> OcoAndCloseCalls { get; } = new();
        public TradeFill? OrderByClientId { get; init; }
        public string? LastLookupClientOrderId { get; private set; }
        public Exception? OrderLookupException { get; init; }
        public Func<Task>? BeforeMarketOrder { get; init; }
        // Null keeps quantities unchanged; set it to mimic the LOT_SIZE step.
        public decimal? QuantityStepSize { get; init; }
        public decimal MinNotional { get; init; }
        public Exception? OcoException { get; init; }
        public int OcoCalls { get; private set; }
        public decimal? LastOcoQuantity { get; private set; }

        public Task InitializeAsync(IEnumerable<string> symbols) => Task.CompletedTask;
        public Task<decimal> NormalizeQuantityAsync(string symbol, decimal quantity) =>
            Task.FromResult(QuantityStepSize is > 0m
                ? Math.Floor(quantity / QuantityStepSize.Value) * QuantityStepSize.Value
                : quantity);
        public Task<bool> MeetsMinNotionalAsync(
            string symbol, decimal quantity, decimal price) =>
            Task.FromResult(quantity > 0 && price > 0 && quantity * price >= MinNotional);
        public Task<decimal> GetCurrentPriceAsync(string symbol) =>
            CurrentPriceCallback?.Invoke(symbol) ?? Task.FromResult(CurrentPrice);
        public Task<List<MarketData>> GetHistoricalCandlesAsync(
            string symbol, DateTime from, DateTime to, string timeframe = "1h") =>
            Task.FromResult(new List<MarketData>());
        public Task<decimal> GetAvailableBalanceAsync(string quoteCurrency) =>
            Task.FromResult(1_000_000m);

        public async Task<TradeFill> PlaceMarketOrderAsync(
            string symbol, string side, decimal quantity, string clientOrderId)
        {
            MarketOrderCalls++;
            LastClientOrderId = clientOrderId;
            if (MarketOrderException is not null)
                throw MarketOrderException;

            if (BeforeMarketOrder is not null)
                await BeforeMarketOrder();

            return MarketOrderFill ??
                new TradeFill("test-order", quantity, 50_000m, 0m, "USDT");
        }

        public Task<TradeFill> PlaceClosingMarketOrderAsync(
            string symbol, string side, decimal quantity)
        {
            ClosingOrderCalls++;
            LastClosingQuantity = quantity;
            OcoAndCloseCalls.Add("sell");
            return Task.FromResult(ClosingOrderFill ??
                new TradeFill("test-close-order", quantity, 50_000m, 0m, "USDT"));
        }
        public Task<string> PlaceLimitOrderAsync(
            string symbol, string side, decimal quantity, decimal price) =>
            Task.FromResult("test-limit-order");
        public Task<List<Trade>> GetOpenExchangePositionsAsync() =>
            Task.FromResult(new List<Trade>());
        public Task<string> PlaceOcoOrderAsync(
            string symbol, string side, decimal quantity,
            decimal stopPrice, decimal limitPrice, string? clientOrderId = null)
        {
            OcoCalls++;
            LastOcoQuantity = quantity;
            LastOcoStopPrice = stopPrice;
            LastOcoLimitPrice = limitPrice;
            if (OcoException is not null)
                return Task.FromException<string>(OcoException);
            return Task.FromResult(OcoOrderId ?? clientOrderId ?? "test-oco");
        }
        public Task<(decimal StopPrice, decimal LimitPrice)> NormalizeOcoPricesAsync(
            string symbol, decimal stopPrice, decimal limitPrice) =>
            Task.FromResult(NormalizeOcoPricesToCents
                ? (decimal.Ceiling(stopPrice * 100m) / 100m,
                    decimal.Floor(limitPrice * 100m) / 100m)
                : (stopPrice, limitPrice));
        public async Task SyncOpenTradesAsync(AppDbContext db, ILogger logger)
        {
            SyncOpenTradesCalls++;
            OcoAndCloseCalls.Add("sync");
            if (SyncOpenTradesAction is not null)
                await SyncOpenTradesAction(db);
        }
        public Task<bool> CancelOrderAsync(string orderId) => Task.FromResult(true);
        public Task<OcoCancellationResult> CancelOcoAsync(
            string symbol, string listClientOrderId)
        {
            LastCancelledOcoId = listClientOrderId;
            OcoAndCloseCalls.Add("cancel");
            return Task.FromResult(new OcoCancellationResult(
                OcoCancellationOutcome, OcoCancellationReason));
        }
        public Task<object> GetOrderStatusAsync(string orderId) =>
            Task.FromResult<object>(new { Id = orderId, Status = "FILLED" });
        public Task<TradeFill?> GetOrderByClientIdAsync(
            string symbol, string clientOrderId)
        {
            LastLookupClientOrderId = clientOrderId;
            if (OrderLookupException is not null)
                return Task.FromException<TradeFill?>(OrderLookupException);

            return Task.FromResult(OrderByClientId);
        }
    }

    internal sealed class TestMarketDataService : IMarketDataService
    {
        public Task<List<MarketData>> GetHistoricalDataAsync(
            string symbol, DateTime from, DateTime to) =>
            Task.FromResult(new List<MarketData>());
        public Task<MarketData?> GetLatestPriceAsync(string symbol) =>
            Task.FromResult<MarketData?>(null);
        public Task<Dictionary<string, decimal>> GetPriceUpdatesAsync(
            List<string> symbols) =>
            Task.FromResult(new Dictionary<string, decimal>());
        public Task<List<MarketData>> CalculateIndicatorsAsync(List<MarketData> data) =>
            Task.FromResult(data);
        public Task RefreshRecentCandlesAsync(
            string symbol, string timeframe = "1m", int limit = 100) =>
            Task.CompletedTask;
    }

    internal sealed class TestSafetyService : ISafetyService
    {
        public bool IsArmed { get; set; }
        public bool IsKillSwitchActive { get; private set; }
        public DateTime? KillSwitchAt { get; private set; }
        public string? KillSwitchReason { get; private set; }

        public void ArmTrading() => IsArmed = true;
        public void DisarmTrading() => IsArmed = false;
        public void ActivateKillSwitch(string reason)
        {
            IsKillSwitchActive = true;
            KillSwitchReason = reason;
            KillSwitchAt = DateTime.UtcNow;
        }
        public void DeactivateKillSwitch()
        {
            IsKillSwitchActive = false;
            KillSwitchReason = null;
            KillSwitchAt = null;
        }
        public void UpdateHighWaterMark(Portfolio portfolio)
        {
            if (portfolio.TotalEquity > portfolio.HighWaterMark)
                portfolio.HighWaterMark = portfolio.TotalEquity;
        }
    }
}
