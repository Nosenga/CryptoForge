using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TradingBot.Data;
using TradingBot.Models;
using TradingBot.Core.Interfaces; // <--- Add this namespace for IBrokerClient

namespace TradingBot.Services
{
    public class TradingBotService : ITradingBotService
    {
        private const string ShadowModeTradeMarker = "SHADOW_MODE";
        private static readonly SemaphoreSlim _tradeLock = new(1, 1);
        private readonly record struct CloseTradeResult(
            Trade? Trade, bool ReconciledFromOco);

        private sealed class OcoCloseAbortedException : InvalidOperationException
        {
            public OcoCloseAbortedException(string message, Exception? inner = null)
                : base(message, inner) { }
        }

        private readonly AppDbContext _context;
        private readonly IMarketDataService _marketDataService;
        private readonly IBrokerClient _brokerClient; // <--- ADDED
        private readonly IConfiguration _configuration;
        private readonly ILogger<TradingBotService> _logger;
        private readonly ISafetyService _safety;
        private readonly ReconciliationGate _reconciliationGate;
        private const decimal FeeRate = 0.001m; // 0.1% Binance rate

        public TradingBotService(
            AppDbContext context,
            IMarketDataService marketDataService,
            IBrokerClient brokerClient, // <--- ADDED TO CONSTRUCTOR
            IConfiguration configuration,
            ILogger<TradingBotService> logger,
            ISafetyService safety)
            : this(
                context, marketDataService, brokerClient, configuration,
                logger, safety,
                new ReconciliationGate(ReconciliationState.Reconciled))
        {
        }

        internal TradingBotService(
            AppDbContext context,
            IMarketDataService marketDataService,
            IBrokerClient brokerClient,
            IConfiguration configuration,
            ILogger<TradingBotService> logger,
            ISafetyService safety,
            ReconciliationGate reconciliationGate)
        {
            _safety = safety;
            _context = context;
            _marketDataService = marketDataService;
            _brokerClient = brokerClient;
            _configuration = configuration;
            _logger = logger;
            _reconciliationGate = reconciliationGate;
        }

        public async Task<Trade> ExecuteTradeAsync(
            string symbol, TradeType type, decimal quantity,
            string? strategy = null, decimal? stopLoss = null,
            decimal? takeProfit = null, double confidence = 80,
            string? signalSource = null, decimal? signalPrice = null)
        {
            if (type == TradeType.Buy && !_reconciliationGate.IsOpen)
            {
                throw new InvalidOperationException(
                    $"Buy refused: startup exchange reconciliation is " +
                    $"{_reconciliationGate.GetState()}.");
            }

            // Hold the lock through the MicroTarget cap check and pending-row save.
            await _tradeLock.WaitAsync();
            try
            {
                return await ExecuteTradeCoreAsync(
                    symbol, type, quantity, strategy, stopLoss, takeProfit,
                    confidence, signalSource, signalPrice);
            }
            finally
            {
                _tradeLock.Release();
            }
        }

        private static string Truncate(string s, int max = 450) =>
            s.Length <= max ? s : s[..max];

        // Trade.Notes is limited to 500 characters; existing content is kept
        // and the appended text is cut short if the limit would be exceeded.
        private static string AppendNote(string? notes, string addition, int max = 500)
        {
            var combined = string.IsNullOrEmpty(notes)
                ? addition
                : $"{notes} | {addition}";
            return combined.Length <= max ? combined : combined[..max];
        }

        private static string DustNote(decimal dustQuantity) =>
            $"DUST_QTY={dustQuantity.ToString(CultureInfo.InvariantCulture)}";

        private async Task<PriceResult> GetCurrentPriceResultAsync(string symbol)
        {
            try
            {
                if (_brokerClient is BinanceBroker binanceBroker)
                {
                    var result = await binanceBroker.GetCurrentPriceResultAsync(symbol);
                    if (result.Status == PriceStatus.Ok && result.Price <= 0)
                        return new PriceResult(PriceStatus.InvalidPayload, 0m,
                            Error: "Price provider returned a non-positive price.");
                    return result;
                }
                if (_brokerClient is PaperBroker paperBroker)
                    return await paperBroker.GetCurrentPriceResultAsync(symbol);

                var price = await _brokerClient.GetCurrentPriceAsync(symbol);
                return price > 0
                    ? PriceResult.Ok(price)
                    : new PriceResult(PriceStatus.InvalidPayload, 0m,
                        Error: "Broker returned a non-positive price.");
            }
            catch (BinanceRateLimitedException exception)
            {
                return PriceResult.RateLimited(exception.RetryAfter);
            }
            catch (Exception exception)
            {
                return new PriceResult(PriceStatus.Failed, 0m,
                    Error: exception.Message);
            }
        }

        private static decimal MicroTargetExitPrice(
            decimal entryPrice, decimal targetPercent, decimal feeRate)
        {
            // Strategy.TakeProfitPercent is the only MicroTarget target source.
            var targetFraction = targetPercent / 100m;
            return entryPrice * (1 + feeRate) *
                (1 + targetFraction) / (1 - feeRate);
        }

        private static bool IsMicroTargetSignalSource(string? signalSource) =>
            signalSource is "MicroTarget" or "MicroTarget (15m)";

        private async Task RecordSignalRejectionAsync(
            string symbol, string? signalSource, decimal? signalPrice,
            string rejectionReason)
        {
            if (string.IsNullOrWhiteSpace(signalSource))
                return;
            var signal = await _context.Signals
                .Where(item => item.Symbol == symbol &&
                    item.Source == signalSource && !item.IsExecuted &&
                    (signalPrice == null || item.Price == signalPrice))
                .OrderByDescending(item => item.GeneratedAt)
                .ThenByDescending(item => item.Id)
                .FirstOrDefaultAsync();
            if (signal is null)
                return;
            signal.RejectionReason = rejectionReason;
            await _context.SaveChangesAsync();
        }

        private static decimal ReadNoteDecimal(
            string? notes, string key, decimal defaultValue)
        {
            if (string.IsNullOrEmpty(notes))
                return defaultValue;

            var match = System.Text.RegularExpressions.Regex.Match(
                notes, $@"{System.Text.RegularExpressions.Regex.Escape(key)}:([^| ]+)");
            return match.Success &&
                   decimal.TryParse(
                       match.Groups[1].Value,
                       NumberStyles.Number,
                       CultureInfo.InvariantCulture,
                       out var value)
                ? value
                : defaultValue;
        }

        private async Task RecordOcoCancelRetryAsync(
            Trade trade, string reason)
        {
            const string marker = "OCO_CANCEL_RETRY:";
            var notes = ClearOcoCancelRetryNote(trade.Notes);
            var retryNote = marker + reason.Replace('|', '/');
            var maxPrefixLength = Math.Max(0, 500 - retryNote.Length - 3);
            if (notes.Length > maxPrefixLength)
                notes = notes[..maxPrefixLength];

            trade.Notes = string.IsNullOrEmpty(notes)
                ? Truncate(retryNote, 500)
                : $"{notes} | {Truncate(retryNote, 500 - notes.Length - 3)}";
            await _context.SaveChangesAsync();
        }

        private static string ClearOcoCancelRetryNote(string? notes)
        {
            if (string.IsNullOrEmpty(notes))
                return string.Empty;

            const string marker = "OCO_CANCEL_RETRY:";
            var markerIndex = notes.IndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0)
                return notes;

            var separatorIndex = notes.LastIndexOf(
                " | ", markerIndex, StringComparison.Ordinal);
            return separatorIndex < 0
                ? notes[..markerIndex].Trim()
                : notes[..separatorIndex];
        }

        private async Task<decimal> GetFeeInQuoteAsync(
            TradeFill fill, string symbol)
        {
            if (string.Equals(fill.FeeAsset, "USDT", StringComparison.OrdinalIgnoreCase))
                return fill.Fee;

            var baseAsset = symbol.EndsWith(
                "USDT", StringComparison.OrdinalIgnoreCase)
                ? symbol[..^4]
                : string.Empty;
            if (string.Equals(
                fill.FeeAsset, baseAsset, StringComparison.OrdinalIgnoreCase))
            {
                return fill.Fee * fill.AveragePrice;
            }

            try
            {
                var feeAssetPrice = await _brokerClient.GetCurrentPriceAsync(
                    $"{fill.FeeAsset}USDT");
                if (feeAssetPrice > 0)
                    return fill.Fee * feeAssetPrice;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not convert {FeeAsset} commission to USDT for {Symbol}",
                    fill.FeeAsset, symbol);
            }

            _logger.LogWarning(
                "Could not convert {FeeAsset} commission to USDT for {Symbol}; " +
                "recording the fee amount without conversion",
                fill.FeeAsset, symbol);
            return fill.Fee;
        }

        private async Task<Trade> ExecuteTradeCoreAsync(
            string symbol, TradeType type, decimal quantity,
            string? strategy, decimal? stopLoss, decimal? takeProfit,
            double confidence, string? signalSource, decimal? signalPrice)
        {
            symbol = symbol.Trim().ToUpperInvariant();
            var allowedSymbols = _configuration
                .GetSection("TradingBot:AllowedSymbols")
                .Get<string[]>() ?? new[] { "BTCUSDT", "ETHUSDT" };
            if (!allowedSymbols
                .Select(allowedSymbol => allowedSymbol.Trim())
                .Contains(symbol, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Symbol {symbol} is not in the allowed trading whitelist.");
            }

            var isMicroTargetTrade = IsMicroTargetSignalSource(signalSource);
            Strategy? tradeStrategy = null;
            if (isMicroTargetTrade)
            {
                tradeStrategy = await _context.Strategies
                    .FirstOrDefaultAsync(item =>
                        item.Type == StrategyType.MicroTarget &&
                        item.Name == strategy);
                if (tradeStrategy is null)
                {
                    throw new InvalidOperationException(
                        $"MicroTarget strategy '{strategy}' was not found.");
                }
            }
            else if (strategy is not null)
            {
                tradeStrategy = await _context.Strategies
                    .FirstOrDefaultAsync(item => item.Name == strategy);
            }

            // Kill switch blocks all order paths, including manual trades.
            if (_safety.IsKillSwitchActive)
            {
                await RecordSignalRejectionAsync(
                    symbol, signalSource, signalPrice, "Kill switch active.");
                throw new InvalidOperationException(
                    $"Kill switch is active: {_safety.KillSwitchReason ?? "operator panic stop"}");
            }

            // Phase 1: long-only spot. Opening a short on Binance Spot is
            // not possible (you can only sell coins you own). Sell is
            // exit-only and lives in CloseTradeAsync. Reject any attempt to
            // open a Sell here rather than silently selling user coins.
            if (type == TradeType.Sell)
                throw new InvalidOperationException(
                    "Sell is exit-only (long-only spot). Use CloseTradeAsync to exit a long.");

            if (isMicroTargetTrade && tradeStrategy is not null)
            {
                var maxDailyTrades = _configuration.GetValue<int>(
                    "TradingBot:MicroTargetMode:MaxDailyTrades", 5);
                var tradeCount = await CountRecentMicroTargetTradesAsync(
                    tradeStrategy.Id, DateTime.UtcNow);
                if (tradeCount >= maxDailyTrades)
                {
                    await RecordSignalRejectionAsync(
                        symbol, signalSource, signalPrice,
                        "MicroTarget daily cap reached.");
                    throw new InvalidOperationException(
                        $"MicroTarget daily trade cap ({maxDailyTrades}) reached for strategy '{tradeStrategy.Name}'.");
                }
            }

            await UpdatePortfolioAsync();
            if (_safety.IsKillSwitchActive)
            {
                await RecordSignalRejectionAsync(
                    symbol, signalSource, signalPrice, "Kill switch active.");
                throw new InvalidOperationException(
                    $"Kill switch is active: {_safety.KillSwitchReason ?? "operator panic stop"}");
            }

            quantity = await _brokerClient.NormalizeQuantityAsync(symbol, quantity);
            if (quantity <= 0)
                throw new InvalidOperationException(
                    $"Quantity too small after rounding for {symbol}.");

            // 1. Get price FROM THE BROKER instead of MarketDataService
            var priceResult = await GetCurrentPriceResultAsync(symbol);
            if (priceResult.Status != PriceStatus.Ok || priceResult.Price <= 0)
                throw new InvalidOperationException(
                    $"Buy aborted: price fetch for {symbol} returned " +
                    $"{priceResult.Status}: {priceResult.Error ?? "no valid price"}.");
            var currentPrice = priceResult.Price;

            if (type == TradeType.Buy && signalPrice is decimal referencePrice)
            {
                var maxDriftPercent = isMicroTargetTrade
                    ? _configuration.GetValue<decimal>(
                        "TradingBot:MicroTargetMode:MaxDriftPercent", 0.1m)
                    : 0.5m;
                var maxDrift = maxDriftPercent / 100m;
                if (currentPrice > referencePrice * (1 + maxDrift))
                {
                    await RecordSignalRejectionAsync(
                        symbol, signalSource, signalPrice,
                        "Drift guard rejected the signal.");
                    throw new InvalidOperationException(
                        $"Price drifted too far from signal. Signal: {referencePrice}, Live: {currentPrice}");
                }
            }

            if (!isMicroTargetTrade && stopLoss is > 0 && takeProfit is > 0)
            {
                var normalizedPrices = await _brokerClient.NormalizeOcoPricesAsync(
                    symbol, stopLoss.Value, takeProfit.Value);
                stopLoss = normalizedPrices.StopPrice;
                takeProfit = normalizedPrices.LimitPrice;

                if (stopLoss.Value >= currentPrice ||
                    takeProfit.Value <= currentPrice)
                {
                    throw new InvalidOperationException(
                        $"OCO stop and take-profit prices are invalid for the current {symbol} price.");
                }
            }
            else if (isMicroTargetTrade &&
                stopLoss is > 0 &&
                stopLoss.Value >= currentPrice)
            {
                throw new InvalidOperationException(
                    $"OCO stop and take-profit prices are invalid for the current {symbol} price.");
            }

            var portfolio = await GetPortfolioAsync();
            var totalCost = quantity * currentPrice;
            var entryFee = totalCost * FeeRate;
            var recordedEntryFee = entryFee;

            // Validate balance for buy trades, including the entry fee.
            if (type == TradeType.Buy &&
                portfolio.CurrentBalance < totalCost + entryFee)
            {
                throw new InvalidOperationException(
                    "Insufficient balance (including fees)");
            }

            var maxPositionSize = _configuration.GetValue<decimal>(
                "TradingBot:MaxPositionSize", 1000m);
            if (totalCost > maxPositionSize)
            {
                throw new InvalidOperationException(
                    $"Trade cost of ${totalCost} exceeds MaxPositionSize of ${maxPositionSize}.");
            }

            var maxOpenPositions = _configuration.GetValue<int>(
                "TradingBot:MaxOpenPositions", 10);
            var openCount = await _context.Trades.CountAsync(
                trade => trade.Status == TradeStatus.Executed ||
                         trade.Status == TradeStatus.Pending);
            if (openCount >= maxOpenPositions)
            {
                throw new InvalidOperationException(
                    $"Cannot open trade. Max open positions ({maxOpenPositions}) reached.");
            }

            // Persist a pending record before sending an order so a process
            // failure cannot leave an exchange position with no local record.
            var isShadowTrade = !_safety.IsArmed;
            var clientOrderId = $"TB-{Guid.NewGuid():N}";
            var trade = new Trade
            {
                Symbol = symbol,
                Type = type,
                EntryPrice = currentPrice,
                Quantity = quantity,
                TotalValue = totalCost,
                StopLoss = stopLoss,
                TakeProfit = takeProfit,
                Strategy = strategy,
                Status = TradeStatus.Pending,
                ExecutedAt = DateTime.UtcNow,
                Confidence = confidence,
                SignalSource = signalSource,
                StrategyId = tradeStrategy?.Id,
                Notes = isShadowTrade
                    ? ShadowModeTradeMarker
                    : $"CLIENT:{clientOrderId}"
            };

            _context.Trades.Add(trade);
            await _context.SaveChangesAsync();

            if (isShadowTrade)
            {
                _logger.LogInformation(
                    "[Shadow Mode] Would have bought {Quantity} {Symbol}",
                    quantity, symbol);
            }
            else
            {
                try
                {
                    await _context.SaveChangesAsync();
                    var fill = await _brokerClient.PlaceMarketOrderAsync(
                        symbol, "BUY", quantity, clientOrderId);
                    var baseAsset = symbol.EndsWith(
                        "USDT", StringComparison.OrdinalIgnoreCase)
                        ? symbol[..^4]
                        : string.Empty;
                    var baseFee = string.Equals(
                        fill.FeeAsset, baseAsset,
                        StringComparison.OrdinalIgnoreCase)
                        ? fill.Fee
                        : 0m;

                    var netQuantity = fill.ExecutedQuantity - baseFee;
                    if (netQuantity <= 0)
                    {
                        throw new InvalidOperationException(
                            $"The filled {symbol} quantity is not positive after fees.");
                    }

                    // A base-asset commission leaves a quantity that is not a
                    // whole number of exchange steps. Only the rounded-down
                    // amount can be protected by an OCO or sold; the remainder
                    // stays on the account as dust.
                    quantity = await _brokerClient.NormalizeQuantityAsync(
                        symbol, netQuantity);
                    if (quantity <= 0)
                    {
                        throw new InvalidOperationException(
                            $"The filled {symbol} quantity rounds to zero after fees.");
                    }
                    var dustQuantity = netQuantity - quantity;

                    currentPrice = fill.AveragePrice;
                    totalCost = fill.ExecutedQuantity * currentPrice;
                    entryFee = string.Equals(
                        fill.FeeAsset, "USDT",
                        StringComparison.OrdinalIgnoreCase)
                        ? fill.Fee
                        : 0m;
                    recordedEntryFee = await GetFeeInQuoteAsync(fill, symbol);

                    trade.Notes = dustQuantity > 0
                        ? AppendNote(fill.OrderId, DustNote(dustQuantity))
                        : fill.OrderId;
                    trade.Quantity = quantity;
                    trade.EntryPrice = currentPrice;
                    trade.Fees = recordedEntryFee;
                    // Cost basis of the tracked quantity only. Cash spent
                    // (totalCost + entryFee) is still debited in full below;
                    // the base-asset fee is counted once, through Fees.
                    trade.TotalValue = quantity * currentPrice;
                }
                catch (OrderRejectedException ex)
                {
                    // Definite rejection: nothing reached the exchange, so there is
                    // nothing to reconcile. Cancel the row so it neither holds an
                    // open-position slot nor lingers as "pending".
                    trade.Status = TradeStatus.Cancelled;
                    trade.ExecutedAt = null;
                    trade.Notes = Truncate($"REJECTED: {ex.Message}");
                    await _context.SaveChangesAsync();
                    _logger.LogWarning(
                        ex,
                        "Broker rejected the order for trade #{TradeId} {Symbol}",
                        trade.Id,
                        symbol);
                    throw new InvalidOperationException(
                        $"Broker rejected the order: {ex.Message}", ex);
                }
                catch (Exception ex)
                {
                    // Outcome unknown (timeout, lost response, or anything unclassified).
                    // The order may exist on the exchange, so the row stays Pending.
                    trade.Notes = Truncate(
                        $"CLIENT:{clientOrderId} | PENDING_RECONCILIATION: {ex.Message}");
                    await _context.SaveChangesAsync();
                    _logger.LogCritical(
                        ex,
                        "Could not confirm market order outcome for pending trade #{TradeId} {Symbol}",
                        trade.Id,
                        symbol);
                    throw new InvalidOperationException(
                        "The broker order outcome is uncertain. The trade remains pending and " +
                        "must be reconciled before retrying.",
                        ex);
                }
            }

            if (isMicroTargetTrade)
            {
                takeProfit = MicroTargetExitPrice(
                    trade.EntryPrice,
                    tradeStrategy!.TakeProfitPercent,
                    FeeRate);
                decimal? normalizedStopPrice = stopLoss;
                if (stopLoss is > 0)
                {
                    var normalizedPrices =
                        await _brokerClient.NormalizeOcoPricesAsync(
                            symbol, stopLoss.Value, takeProfit.Value);
                    normalizedStopPrice = normalizedPrices.StopPrice;
                    takeProfit = normalizedPrices.LimitPrice;
                    if (normalizedStopPrice.Value >= trade.EntryPrice)
                    {
                        throw new InvalidOperationException(
                            $"MicroTarget stop-loss {normalizedStopPrice} is not below the fill price {trade.EntryPrice}.");
                    }
                }

                if (takeProfit.Value <= trade.EntryPrice)
                {
                    throw new InvalidOperationException(
                        $"MicroTarget take-profit {takeProfit} is not above the fill price {trade.EntryPrice}.");
                }

                stopLoss = normalizedStopPrice;
                trade.StopLoss = stopLoss;
                trade.TakeProfit = takeProfit;
            }

            trade.Fees = recordedEntryFee;
            trade.Status = TradeStatus.Executed;

            // CurrentBalance is actual cash; realized P&L is reported
            // separately but is already reflected in cash after a close.
            var portfolioDebit = totalCost + entryFee;
            await SaveChangesWithPortfolioRetryAsync(
                portfolio,
                latestPortfolio =>
                {
                    latestPortfolio.CurrentBalance -= portfolioDebit;
                    latestPortfolio.LastUpdated = DateTime.UtcNow;
                });

            if (!isShadowTrade && stopLoss is > 0 && takeProfit is > 0)
            {
                if (!await _brokerClient.MeetsMinNotionalAsync(
                        symbol, quantity, trade.EntryPrice))
                {
                    // The exchange would refuse both the OCO and a market
                    // sell, so neither is attempted. The position is left
                    // open and flagged for manual review.
                    trade.Notes = AppendNote(
                        trade.Notes,
                        "OCO_SKIPPED: below min notional after fee rounding; position unprotected");
                    await _context.SaveChangesAsync();
                    _logger.LogCritical(
                        "OCO skipped for trade #{TradeId} {Symbol}: quantity {Quantity} is below the exchange minimum notional",
                        trade.Id, symbol, quantity);
                    throw new InvalidOperationException(
                        $"Trade #{trade.Id} {symbol} is below the exchange minimum notional after " +
                        "fee rounding. No OCO was placed; the position requires manual review.");
                }

                try
                {
                    var ocoClientOrderId = await _brokerClient.PlaceOcoOrderAsync(
                        symbol, "SELL", quantity, stopLoss.Value, takeProfit.Value);
                    trade.OcoListId = ocoClientOrderId;
                    await _context.SaveChangesAsync();
                }
                catch (OcoPlacementOutcomeUnknownException ex)
                {
                    trade.OcoListId = ex.ClientOrderId;
                    await _context.SaveChangesAsync();

                    _logger.LogCritical(
                        ex,
                        "OCO placement status is uncertain for {Symbol}; leaving trade #{TradeId} open",
                        symbol,
                        trade.Id);
                    throw new InvalidOperationException(
                        "OCO placement status is uncertain. The position remains open; " +
                        "check Binance before taking further action.",
                        ex);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "OCO placement failed for {Symbol}; attempting an emergency close",
                        symbol);

                    try
                    {
                        var closeResult = await CloseTradeCoreAsync(trade.Id);
                        if (closeResult.Trade == null)
                        {
                            throw new InvalidOperationException(
                                $"Trade #{trade.Id} could not be closed after OCO placement failed.");
                        }

                        // Keep the reason on the row; the log may not survive.
                        closeResult.Trade.Notes = AppendNote(
                            closeResult.Trade.Notes,
                            $"OCO_FAILED; emergency closed: {ex.Message}");
                        await _context.SaveChangesAsync();

                        await UpdatePortfolioAsync();
                    }
                    catch (Exception closeException)
                    {
                        trade.Notes =
                            $"{trade.Notes} | OCO_FAILED; emergency close also failed";
                        await _context.SaveChangesAsync();
                        _logger.LogCritical(
                            closeException,
                            "Emergency close failed for trade #{TradeId} {Symbol} after OCO failure",
                            trade.Id,
                            symbol);
                        throw new InvalidOperationException(
                            "Could not secure the position with OCO, and the emergency close failed. " +
                            "The position remains open and requires immediate review.",
                            new AggregateException(ex, closeException));
                    }

                    throw new InvalidOperationException(
                        "Could not secure the position with OCO. The position was closed.",
                        ex);
                }
            }

            // Refresh after OCO placement so the trade and its protection are
            // already persisted before the portfolio refresh does more I/O.
            await UpdatePortfolioAsync();

            _logger.LogInformation(
                "Executed {Type} trade for {Symbol}: {Quantity} @ {Price}",
                type, symbol, quantity, currentPrice);

            return trade;
        }

        public async Task<Trade?> CloseTradeAsync(int tradeId)
        {
            var result = await CloseTradeWithOutcomeAsync(tradeId);
            return result.Trade;
        }

        public async Task<Trade> VerifyImportedTradeAsync(
            int tradeId, decimal entryPrice)
        {
            var trade = await _context.Trades
                .FirstOrDefaultAsync(item => item.Id == tradeId);
            if (trade is null ||
                trade.Status != TradeStatus.Executed ||
                !ExchangePositionImporter.IsImportedUnverified(trade))
            {
                throw new InvalidOperationException(
                    "Trade is not an imported position.");
            }

            if (entryPrice <= 0)
            {
                throw new InvalidOperationException(
                    "Entry price must be greater than zero.");
            }

            trade.EntryPrice = entryPrice;
            trade.TotalValue = entryPrice * trade.Quantity;
            trade.Notes =
                ExchangePositionImporter.RemoveImportedMarker(trade.Notes);
            await _context.SaveChangesAsync();
            return trade;
        }

        private async Task<CloseTradeResult> CloseTradeWithOutcomeAsync(
            int tradeId)
        {
            await _tradeLock.WaitAsync();
            try
            {
                return await CloseTradeCoreAsync(tradeId);
            }
            finally
            {
                _tradeLock.Release();
            }
        }

        private async Task<CloseTradeResult> CloseTradeCoreAsync(int tradeId)
        {
            var trade = await _context.Trades.FindAsync(tradeId);
            if (trade == null || trade.Status != TradeStatus.Executed)
                return new CloseTradeResult(null, false);

            // Phase 0: explicit kill-switch policy.
            // Closes are ALLOWED while the kill switch is active on purpose —
            // the point of a panic stop is to let the operator flatten positions,
            // not trap them. Only *opens* are blocked (see ExecuteTradeAsync).
            // If you ever want closes blocked too, add an explicit forceClose
            // parameter and gate on it — do NOT change this silently.

            // Get current price FROM THE BROKER
            var priceResult = await GetCurrentPriceResultAsync(trade.Symbol);
            if (priceResult.Status != PriceStatus.Ok || priceResult.Price <= 0)
            {
                _logger.LogWarning(
                    "CloseTradeAsync skipped for #{Id} {Symbol}: price fetch status {Status}: {Error}",
                    trade.Id, trade.Symbol, priceResult.Status, priceResult.Error);
                return new CloseTradeResult(null, false);
            }
            var currentPrice = priceResult.Price;

            var closeSide = trade.Type == TradeType.Buy ? "SELL" : "BUY";
            if (!string.IsNullOrEmpty(trade.OcoListId))
            {
                OcoCancellationResult cancellation;
                try
                {
                    cancellation = await _brokerClient.CancelOcoAsync(
                        trade.Symbol, trade.OcoListId);
                }
                catch (Exception exception)
                {
                    var reason =
                        $"OCO cancel outcome is unknown: {exception.Message}";
                    await RecordOcoCancelRetryAsync(trade, reason);
                    throw new OcoCloseAbortedException(
                        $"Could not confirm OCO cancellation. {reason}",
                        exception);
                }

                if (cancellation.Status ==
                    OcoCancellationStatus.AlreadyFilledOrExpired)
                {
                    try
                    {
                        await _brokerClient.SyncOpenTradesAsync(
                            _context, _logger);
                        await _context.Entry(trade).ReloadAsync();
                    }
                    catch (Exception exception)
                    {
                        var reason =
                            $"OCO is already complete but reconciliation failed: {exception.Message}";
                        await RecordOcoCancelRetryAsync(trade, reason);
                        throw new OcoCloseAbortedException(reason, exception);
                    }

                    if (trade.Status != TradeStatus.Executed)
                        return new CloseTradeResult(trade, true);

                    var incompleteReason =
                        $"{cancellation.Reason ?? "The exchange reports the OCO is already complete."} " +
                        "No closing fill has been reconciled yet.";
                    await RecordOcoCancelRetryAsync(trade, incompleteReason);
                    throw new OcoCloseAbortedException(incompleteReason);
                }

                if (cancellation.Status != OcoCancellationStatus.Cancelled)
                {
                    var reason = cancellation.Reason ??
                        "The exchange did not confirm OCO cancellation.";
                    await RecordOcoCancelRetryAsync(trade, reason);
                    _logger.LogWarning(
                        "Aborting close of trade #{TradeId}; OCO {OcoListId} cancellation is unconfirmed: {Reason}",
                        trade.Id, trade.OcoListId, reason);
                    throw new OcoCloseAbortedException(
                        $"Failed to confirm OCO cancellation. {reason}");
                }

                trade.Notes = ClearOcoCancelRetryNote(trade.Notes);
                trade.OcoListId = null;
                await _context.SaveChangesAsync();
            }

            TradeFill closeFill;
            var isShadowTrade = trade.Notes?.StartsWith(
                ShadowModeTradeMarker, StringComparison.Ordinal) == true;
            if (isShadowTrade)
            {
                closeFill = new TradeFill(
                    ShadowModeTradeMarker, trade.Quantity, currentPrice, 0m, "USDT");
                _logger.LogInformation(
                    "[Shadow Mode] Would have sold {Quantity} {Symbol}",
                    trade.Quantity, trade.Symbol);
            }
            else
            {
                try
                {
                    closeFill = await _brokerClient.PlaceClosingMarketOrderAsync(
                        trade.Symbol, closeSide, trade.Quantity);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "CloseTradeAsync failed to place broker order for #{Id} {Symbol}",
                        trade.Id, trade.Symbol);
                    throw new InvalidOperationException(
                        $"Broker rejected the close order: {ex.Message}", ex);
                }
            }

            if (closeFill.ExecutedQuantity <= 0)
            {
                throw new InvalidOperationException(
                    $"The close order for trade #{trade.Id} returned no executed quantity.");
            }

            var exitValue = closeFill.ExecutedQuantity * closeFill.AveragePrice;
            var exitFee = await GetFeeInQuoteAsync(closeFill, trade.Symbol);
            var entryValue = trade.TotalValue ??
                trade.EntryPrice * trade.Quantity;
            var previousExitFees = ReadNoteDecimal(
                trade.Notes, "OCO_EXIT_FEE_TOTAL", 0m);
            var remainingEntryFees = ReadNoteDecimal(
                trade.Notes,
                "OCO_ENTRY_FEE_REMAINING",
                Math.Max(trade.Fees - previousExitFees, 0m));
            var quoteExitFee = string.Equals(
                closeFill.FeeAsset, "USDT",
                StringComparison.OrdinalIgnoreCase)
                ? closeFill.Fee
                : 0m;
            var grossPnL = trade.Type == TradeType.Buy
                ? exitValue - entryValue
                : entryValue - exitValue;
            var closingProfitLoss = grossPnL - remainingEntryFees - exitFee;
            var previousProfitLoss = trade.ProfitLoss ?? 0m;
            var previousClosedQuantity = ReadNoteDecimal(
                trade.Notes, "OCO_CLOSED_QTY_TOTAL", 0m);
            var previousClosedQuote = ReadNoteDecimal(
                trade.Notes, "OCO_CLOSED_QUOTE_TOTAL", 0m);
            var previousClosedCost = ReadNoteDecimal(
                trade.Notes, "OCO_CLOSED_COST_TOTAL", 0m);
            var totalClosedQuantity =
                previousClosedQuantity + closeFill.ExecutedQuantity;
            var totalClosedQuote = previousClosedQuote + exitValue;
            var totalClosedCost = previousClosedCost + entryValue;

            trade.ProfitLoss = previousProfitLoss + closingProfitLoss;
            trade.Fees += exitFee;

            trade.Status = TradeStatus.Closed;
            trade.ExitPrice = totalClosedQuote / totalClosedQuantity;
            trade.ClosedAt = DateTime.UtcNow;
            trade.Quantity = totalClosedQuantity;
            trade.TotalValue = totalClosedCost;
            trade.Notes = string.IsNullOrEmpty(trade.Notes)
                ? closeFill.OrderId
                : $"{trade.Notes} | close={closeFill.OrderId}";

            // Return actual sale proceeds to cash. RealizedPnL is a reporting
            // metric and must not be added to TotalEquity a second time.
            var portfolio = await GetPortfolioAsync();
            var portfolioCredit = exitValue - quoteExitFee;

            var importedUnverified =
                ExchangePositionImporter.IsImportedUnverified(trade);
            if (!importedUnverified && !string.IsNullOrEmpty(trade.Strategy))
            {
                var owningStrategy = await _context.Strategies
                    .FirstOrDefaultAsync(s => s.Name == trade.Strategy);
                if (owningStrategy != null)
                {
                    owningStrategy.TotalTrades++;
                    if (trade.ProfitLoss > 0) owningStrategy.WinningTrades++;
                    else if (trade.ProfitLoss < 0) owningStrategy.LosingTrades++;
                    owningStrategy.TotalProfitLoss += closingProfitLoss;
                    owningStrategy.LastExecutedAt = DateTime.UtcNow;
                }
            }

            await SaveChangesWithPortfolioRetryAsync(
                portfolio,
                latestPortfolio =>
                {
                    latestPortfolio.CurrentBalance += portfolioCredit;
                    latestPortfolio.RealizedPnL += closingProfitLoss;

                    if (!importedUnverified)
                    {
                        if (trade.ProfitLoss > 0)
                            latestPortfolio.WinningTrades++;
                        else if (trade.ProfitLoss < 0)
                            latestPortfolio.LosingTrades++;

                        latestPortfolio.TotalTrades++;
                    }
                    latestPortfolio.LastUpdated = DateTime.UtcNow;
                });

            _logger.LogInformation(
                "Closed trade #{Id} for {Symbol}: P&L = {PnL:C}",
                tradeId, trade.Symbol, trade.ProfitLoss);

            return new CloseTradeResult(trade, false);
        }

        private async Task SaveChangesWithPortfolioRetryAsync(
            Portfolio portfolio, Action<Portfolio> applyPortfolioChanges)
        {
            const int maxAttempts = 3;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                applyPortfolioChanges(portfolio);
                try
                {
                    await _context.SaveChangesAsync();
                    return;
                }
                catch (DbUpdateConcurrencyException exception)
                {
                    var portfolioEntry = exception.Entries
                        .FirstOrDefault(entry =>
                            ReferenceEquals(entry.Entity, portfolio));
                    if (portfolioEntry is null)
                        throw;

                    if (attempt == maxAttempts - 1)
                        throw;

                    var databaseValues =
                        await portfolioEntry.GetDatabaseValuesAsync();
                    if (databaseValues is null)
                    {
                        throw new InvalidOperationException(
                            "Portfolio was deleted while saving a trade.",
                            exception);
                    }

                    portfolioEntry.OriginalValues.SetValues(databaseValues);
                    portfolioEntry.CurrentValues.SetValues(databaseValues);
                    _logger.LogWarning(
                        exception,
                        "Retrying trade save after a portfolio concurrency conflict (attempt {Attempt}).",
                        attempt + 2);
                }
            }
        }

        public async Task<List<Trade>> GetOpenTradesAsync()
        {
            // StopLossHit / TakeProfitHit trades are excluded here because
            // they are closed, and included in closed-trade dashboard stats.
            return await _context.Trades
                .Where(t => t.Status == TradeStatus.Executed)
                .OrderByDescending(t => t.ExecutedAt)
                .ToListAsync();
        }

        public async Task<List<Trade>> GetTradeHistoryAsync(int count = 100)
        {
            return await _context.Trades
                .OrderByDescending(t => t.CreatedAt)
                .Take(count)
                .ToListAsync();
        }

        public async Task<Portfolio> GetPortfolioAsync()
        {
            var portfolio = await _context.Portfolio.FirstOrDefaultAsync();
            if (portfolio == null)
            {
                portfolio = new Portfolio();
                _context.Portfolio.Add(portfolio);
                await _context.SaveChangesAsync();
            }
            return portfolio;
        }

        public async Task<Portfolio> UpdatePortfolioAsync()
        {
            var portfolio = await GetPortfolioAsync();
            var openTrades = await GetOpenTradesAsync();

            decimal unrealizedPnL = 0;
            decimal openMarketValue = 0;
            var hasMissingPrice = false;
            var symbols = openTrades.Select(t => t.Symbol).Distinct().ToList();

            // Use Broker for prices to ensure accuracy
            var prices = new Dictionary<string, PriceResult>();
            foreach (var sym in symbols)
            {
                prices[sym] = await GetCurrentPriceResultAsync(sym);
            }

            foreach (var trade in openTrades)
            {
                if (!prices.TryGetValue(trade.Symbol, out var priceResult) ||
                    priceResult.Status != PriceStatus.Ok || priceResult.Price <= 0)
                {
                    hasMissingPrice = true;
                    _logger.LogWarning(
                        "Skipping P&L for trade #{Id} {Symbol}: price status {Status}: {Error}",
                        trade.Id, trade.Symbol,
                        priceResult?.Status ?? PriceStatus.Failed,
                        priceResult?.Error ?? "price result missing");
                    continue;
                }
                var currentPrice = priceResult.Price;

                var grossPnL = trade.Type == TradeType.Buy
                    ? (currentPrice - trade.EntryPrice) * trade.Quantity
                    : (trade.EntryPrice - currentPrice) * trade.Quantity;
                unrealizedPnL += grossPnL - trade.Fees;
                if (trade.Type == TradeType.Buy)
                    openMarketValue += trade.Quantity * currentPrice;
            }

            if (!hasMissingPrice)
            {
                portfolio.UnrealizedPnL = unrealizedPnL;
                portfolio.TotalEquity = portfolio.CurrentBalance + openMarketValue;
            }
            portfolio.LastUpdated = DateTime.UtcNow;

            CheckRiskLimits(portfolio, hasMissingPrice);

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                _logger.LogInformation(
                    "Concurrency conflict on Portfolio update. Using the latest database state.");
                _context.Entry(portfolio).State = EntityState.Detached;
                portfolio = await _context.Portfolio
                    .AsNoTracking()
                    .FirstOrDefaultAsync()
                    ?? throw new InvalidOperationException(
                        "Portfolio was deleted while updating its latest state.");
            }

            return portfolio;
        }

        private void CheckRiskLimits(Portfolio portfolio, bool hasMissingPrice)
        {
            if (hasMissingPrice)
            {
                _logger.LogDebug(
                    "Skipping risk checks because an open-trade price is unavailable");
                return;
            }

            var now = DateTime.UtcNow;
            if (portfolio.LastRiskCheckDate.Date < now.Date)
                portfolio.StartOfDayEquity = portfolio.TotalEquity;

            portfolio.LastRiskCheckDate = now;
            _safety.UpdateHighWaterMark(portfolio);

            var dailyLossLimitPercent = _configuration.GetValue<decimal>(
                "TradingBot:RiskManagement:DailyLossLimitPercent", 3m);
            var maxDrawdownLimitPercent = _configuration.GetValue<decimal>(
                "TradingBot:RiskManagement:MaxDrawdownLimitPercent", 10m);

            if (portfolio.StartOfDayEquity > 0)
            {
                var lossPercent =
                    (portfolio.StartOfDayEquity - portfolio.TotalEquity) /
                    portfolio.StartOfDayEquity * 100;
                if (lossPercent >= dailyLossLimitPercent &&
                    !_safety.IsKillSwitchActive)
                {
                    _safety.ActivateKillSwitch("Daily Loss Limit Hit");
                    _logger.LogCritical(
                        "Kill switch activated: Daily Loss Limit Hit");
                }
            }

            var drawdownThreshold = portfolio.HighWaterMark *
                (1 - maxDrawdownLimitPercent / 100);
            if (portfolio.HighWaterMark > 0 &&
                portfolio.TotalEquity < drawdownThreshold &&
                !_safety.IsKillSwitchActive)
            {
                _safety.ActivateKillSwitch("Max Drawdown Limit Hit");
                _logger.LogCritical(
                    "Kill switch activated: Max Drawdown Limit Hit");
            }
        }

        public async Task ResolvePendingTradesAsync()
        {
            var pendingTrades = await _context.Trades
                .Where(trade =>
                    trade.Status == TradeStatus.Pending &&
                    trade.Notes != null &&
                    trade.Notes.StartsWith("CLIENT:"))
                .ToListAsync();

            foreach (var trade in pendingTrades)
            {
                var clientOrderId = trade.Notes!
                    ["CLIENT:".Length..]
                    .Split(' ', '|')[0];

                TradeFill? fill;
                try
                {
                    fill = await _brokerClient.GetOrderByClientIdAsync(
                        trade.Symbol, clientOrderId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Could not reconcile pending trade #{Id} ({Symbol}); leaving it pending",
                        trade.Id, trade.Symbol);
                    continue;
                }

                if (fill is not null)
                {
                    var baseAsset = trade.Symbol.EndsWith(
                        "USDT", StringComparison.OrdinalIgnoreCase)
                        ? trade.Symbol[..^4]
                        : string.Empty;
                    var baseFee = string.Equals(
                        fill.FeeAsset, baseAsset,
                        StringComparison.OrdinalIgnoreCase)
                        ? fill.Fee
                        : 0m;
                    var netQuantity = fill.ExecutedQuantity - baseFee;
                    if (netQuantity <= 0 || fill.AveragePrice <= 0)
                    {
                        _logger.LogError(
                            "Order lookup for pending trade #{Id} returned invalid fills; leaving it pending",
                            trade.Id);
                        continue;
                    }

                    decimal quantity;
                    try
                    {
                        quantity = await _brokerClient.NormalizeQuantityAsync(
                            trade.Symbol, netQuantity);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not round the filled quantity for pending trade #{Id} ({Symbol}); leaving it pending",
                            trade.Id, trade.Symbol);
                        continue;
                    }

                    if (quantity <= 0)
                    {
                        _logger.LogError(
                            "Filled quantity for pending trade #{Id} rounds to zero after fees; leaving it pending",
                            trade.Id);
                        continue;
                    }
                    var dustQuantity = netQuantity - quantity;

                    var totalCost = fill.ExecutedQuantity * fill.AveragePrice;
                    var quoteFee = string.Equals(
                        fill.FeeAsset, "USDT",
                        StringComparison.OrdinalIgnoreCase)
                        ? fill.Fee
                        : 0m;
                    trade.Status = TradeStatus.Executed;
                    trade.Quantity = quantity;
                    trade.EntryPrice = fill.AveragePrice;
                    // Cost basis of the tracked quantity; cash is debited in full below.
                    trade.TotalValue = quantity * fill.AveragePrice;
                    trade.Fees = await GetFeeInQuoteAsync(fill, trade.Symbol);
                    trade.Notes = $"{trade.Notes} | ORDER:{fill.OrderId} | Resolved: Filled";
                    if (dustQuantity > 0)
                        trade.Notes = AppendNote(trade.Notes, DustNote(dustQuantity));

                    var portfolio = await GetPortfolioAsync();
                    portfolio.CurrentBalance -= totalCost + quoteFee;
                    portfolio.LastUpdated = DateTime.UtcNow;

                    _logger.LogWarning(
                        "Resolved Pending trade #{Id} ({Symbol}) as FILLED.",
                        trade.Id, trade.Symbol);
                }
                else
                {
                    trade.Status = TradeStatus.Cancelled;
                    trade.ExecutedAt = null;
                    trade.Notes = $"{trade.Notes} | Resolved: Cancelled";
                    _logger.LogWarning(
                        "Resolved Pending trade #{Id} ({Symbol}) as CANCELLED.",
                        trade.Id, trade.Symbol);
                }
            }

            await _context.SaveChangesAsync();
        }

        public async Task<bool> CheckStopLossAndTakeProfitAsync()
{
    var openTrades = await GetOpenTradesAsync();
    var anyClosed = false;
    var prices = new Dictionary<string, PriceResult>(StringComparer.OrdinalIgnoreCase);

    foreach (var trade in openTrades)
    {
        if (!prices.TryGetValue(trade.Symbol, out var priceResult))
        {
            priceResult = await GetCurrentPriceResultAsync(trade.Symbol);
            prices[trade.Symbol] = priceResult;
        }
        if (priceResult.Status != PriceStatus.Ok || priceResult.Price <= 0)
        {
            _logger.LogWarning(
                "SL/TP check skipped for trade #{Id} {Symbol}: price status {Status}: {Error}",
                trade.Id, trade.Symbol, priceResult.Status, priceResult.Error);
            continue;
        }
        var currentPrice = priceResult.Price;

        // --- LOGIC FOR BUY POSITIONS ---
        if (trade.Type == TradeType.Buy)
        {
            if (trade.StopLoss.HasValue && currentPrice <= trade.StopLoss.Value)
            {
                anyClosed |= await TryCloseTriggeredTradeAsync(
                    trade, TradeStatus.StopLossHit);
            }
            else if (trade.TakeProfit.HasValue &&
                currentPrice >= trade.TakeProfit.Value)
            {
                anyClosed |= await TryCloseTriggeredTradeAsync(
                    trade, TradeStatus.TakeProfitHit);
            }
            else
            {
                var marketData = await _context.MarketData
                    .Where(data =>
                        data.Symbol == trade.Symbol &&
                        data.Timeframe == "1h" &&
                        data.IsClosed)
                    .OrderByDescending(data => data.Timestamp)
                    .FirstOrDefaultAsync();
                if (marketData?.ATR is not > 0m)
                    continue;

                var trailingDistance = marketData.ATR.Value * 2.0m;
                var newStopLoss = currentPrice - trailingDistance;
                if (newStopLoss > 0 &&
                    (trade.StopLoss is null ||
                     newStopLoss > trade.StopLoss.Value))
                {
                    trade.StopLoss = newStopLoss;
                    await _context.SaveChangesAsync();
                    _logger.LogInformation(
                        "Trailing stop updated for trade #{Id} to {NewSL}",
                        trade.Id, newStopLoss);
                }
            }
        }
        // Phase 1: long-only spot. Short SL/TP logic removed.
        // If a Sell-type trade ever exists in the DB (legacy data), it will
        // be ignored here — Phase 1 DB wipe removes old shorts anyway.
    }

    if (anyClosed) await _context.SaveChangesAsync();
    return anyClosed;
}

        private async Task<bool> TryCloseTriggeredTradeAsync(
            Trade trade, TradeStatus triggeredStatus)
        {
            try
            {
                var result = await CloseTradeWithOutcomeAsync(trade.Id);
                if (result.Trade is null)
                    return trade.Status != TradeStatus.Executed;

                if (result.ReconciledFromOco)
                    return true;

                result.Trade.Status = triggeredStatus;
                return true;
            }
            catch (OcoCloseAbortedException exception)
            {
                _logger.LogWarning(
                    exception,
                    "SL/TP close for trade #{TradeId} was deferred; it will be retried on the next tick",
                    trade.Id);
                return false;
            }
        }

        public async Task<int> RunAutoTradingCycleAsync()
        {
            if (_safety.IsKillSwitchActive)
            {
                var blockedSignals = await _context.Signals
                    .Where(signal => !signal.IsExecuted &&
                        (signal.ExpiresAt == null || signal.ExpiresAt > DateTime.UtcNow))
                    .ToListAsync();
                foreach (var signal in blockedSignals)
                    signal.RejectionReason = "Kill switch active.";
                if (blockedSignals.Count > 0)
                    await _context.SaveChangesAsync();
                _logger.LogInformation(
                    "Auto-trading skipped: kill switch active ({Reason})",
                    _safety.KillSwitchReason);
                return 0;
            }

            var actionsTaken = 0;
            var maxOpenPositions = _configuration
                .GetValue<int>("TradingBot:MaxOpenPositions", 10);

            var strategiesToProcess = await _context.Strategies
                .Where(strategy =>
                    strategy.Status == StrategyStatus.Active ||
                    _context.Trades.Any(trade =>
                        trade.StrategyId == strategy.Id &&
                        trade.Status == TradeStatus.Executed))
                .ToListAsync();

            if (!strategiesToProcess.Any()) return 0;

            var allowedSymbols = _configuration
                .GetSection("TradingBot:AllowedSymbols")
                .Get<string[]>() ?? new[] { "BTCUSDT", "ETHUSDT" };
            allowedSymbols = allowedSymbols
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                .Select(symbol => symbol.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var pendingSignals = await _context.Signals
                .Where(s => allowedSymbols.Contains(s.Symbol) &&
                    !s.IsExecuted &&
                    (s.ExpiresAt == null || s.ExpiresAt > DateTime.UtcNow))
                .OrderByDescending(s => s.GeneratedAt)
                .ToListAsync();

            if (!pendingSignals.Any()) return 0;

            // Get the portfolio ONCE before the loops so we can use it for both BUY and SELL
            var portfolio = await GetPortfolioAsync();

            // Item P8: Market Desk router. Reads the market once per symbol per cycle
            // and only lets a BUY continue when its strategy fits. Never blocks exits.
            var marketDesk = new MarketDeskService(_context, _configuration);
            var deskOn = marketDesk.Enabled;
            var deskReadings = new Dictionary<string, MarketReading>(StringComparer.Ordinal);

            // Paper shorts (paper only, never orders): cover any that hit stop or target.
            var paperShorts = new PaperShortService(_context);
            var shortsOn = deskOn && PaperShortService.IsEnabled(_configuration);
            if (shortsOn)
            {
                try { await paperShorts.MonitorAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[Paper shorts] monitor skipped this cycle"); }
            }

            foreach (var strategy in strategiesToProcess)
            {
                var isStrategyActive = await _context.Strategies
                    .Where(item => item.Id == strategy.Id)
                    .Select(item => item.Status == StrategyStatus.Active)
                    .SingleAsync();

                if (isStrategyActive &&
                    strategy.Type == StrategyType.MicroTarget)
                {
                    if (!_configuration.GetValue<bool>(
                            "TradingBot:MicroTargetMode:Enabled"))
                        continue;

                    var dailyTrades = await CountRecentMicroTargetTradesAsync(
                        strategy.Id, DateTime.UtcNow);
                    var maxDailyTrades = _configuration.GetValue<int>(
                        "TradingBot:MicroTargetMode:MaxDailyTrades", 5);
                    if (dailyTrades >= maxDailyTrades)
                    {
                        foreach (var blocked in pendingSignals.Where(s =>
                                     s.Symbol == strategy.Symbol &&
                                     (s.Source == "MicroTarget" || s.Source == "MicroTarget (15m)")))
                            blocked.RejectionReason = "MicroTarget daily cap reached.";
                        await _context.SaveChangesAsync();
                        continue;
                    }
                }

                var source = SignalSourceFor(strategy.Type);
                if (source == null) continue;

                // Only act on the freshest pending signal per symbol for this strategy.
                var latestPerSymbol = pendingSignals
                    .Where(s =>
                        (s.Source == source ||
                         s.Source == $"{source} (15m)") &&
                        s.Symbol == strategy.Symbol)
                    .GroupBy(s => s.Symbol)
                    .Select(g => g.OrderByDescending(s => s.GeneratedAt).First());

                foreach (var signal in latestPerSymbol)
                {
                    var openTrade = await _context.Trades.FirstOrDefaultAsync(t =>
                        t.StrategyId == strategy.Id &&
                        t.Symbol == signal.Symbol &&
                        t.Status == TradeStatus.Executed);

                    var isBuySignal = signal.Type == SignalType.Buy || signal.Type == SignalType.StrongBuy;
                    var isSellSignal = signal.Type == SignalType.Sell || signal.Type == SignalType.StrongSell;

                    // A buy signal from the strategy covers its open paper short (paper only).
                    if (shortsOn && isBuySignal)
                        await paperShorts.CoverAsync(strategy.Name, signal.Symbol, signal.Price, "buy signal");

                    if (!isStrategyActive && !isSellSignal)
                    {
                        signal.RejectionReason = strategy.PausedBy == StrategyPauseSource.Manual
                            ? "Strategy paused manually."
                            : "Strategy paused by regime.";
                        signal.IsExecuted = true;
                        continue;
                    }

                    if (isBuySignal && !_reconciliationGate.IsOpen)
                    {
                        signal.RejectionReason =
                            "Startup exchange reconciliation is incomplete; new buys are disabled.";
                        signal.IsExecuted = true;
                        continue;
                    }

                    // Skip duplicate buys, but allow sell signals to reach the exit path.
                    if (openTrade != null && isBuySignal)
                    {
                        signal.RejectionReason = "Strategy already has an open position.";
                        signal.IsExecuted = true;
                        continue;
                    }

                    if (isBuySignal && deskOn)
                    {
                        if (!deskReadings.TryGetValue(signal.Symbol, out var reading))
                        {
                            reading = await marketDesk.ReadAsync(signal.Symbol);
                            deskReadings[signal.Symbol] = reading;
                        }
                        var route = MarketDeskService.Route(strategy.Type, reading);
                        if (!route.Fits)
                        {
                            signal.RejectionReason = Clip("Market Desk: " + route.Reason, 200);
                            signal.IsExecuted = true;
                            _logger.LogInformation("[Market Desk] {Reason}", route.Reason);
                            continue;
                        }
                        signal.Reason = Clip(string.IsNullOrWhiteSpace(signal.Reason)
                            ? "Market Desk: " + route.Reason
                            : signal.Reason + " | Market Desk: " + route.Reason, 500);
                    }

                    // --- BUY LOGIC ---
                    if (isBuySignal)
                    {
                        var openCount = await _context.Trades.CountAsync(t => t.Status == TradeStatus.Executed);
                        if (openCount >= maxOpenPositions)
                        {
                            signal.RejectionReason = "Maximum open positions reached.";
                            signal.IsExecuted = true;
                            continue;
                        }

                        var maxPosSize = _configuration.GetValue<decimal>("TradingBot:MaxPositionSize", 500m);

                        var riskAmount = portfolio.CurrentBalance * (strategy.RiskPerTradePercent / 100);
                        var stopLossAmount = signal.Price * (strategy.StopLossPercent / 100);
                        var rawQuantity = stopLossAmount > 0 ? riskAmount / stopLossAmount : 0;

                        var rawCost = rawQuantity * signal.Price;

                        decimal quantity = rawQuantity;
                        if (rawCost > maxPosSize)
                        {
                            quantity = maxPosSize / signal.Price;
                        }

                        if (quantity <= 0)
                        {
                            signal.RejectionReason = "Trade quantity is below the executable minimum.";
                            signal.IsExecuted = true;
                            continue;
                        }

                        var cost = quantity * signal.Price;

                        // //--- SAFETY CHECK FOR BUY ---
                        // var maxPositionSize = _configuration.GetValue<decimal>("TradingBot:MaxPositionSize", 500m);
                        // if (cost > maxPositionSize)
                        // {
                        //     _logger.LogWarning("BUY Trade cost of {Cost} exceeds MaxPositionSize of {Max}. Skipping trade.", cost, maxPositionSize);
                        //     signal.IsExecuted = true;
                        //     continue;
                        // }
                        // //----------------------------

                        if (cost > portfolio.CurrentBalance)
                        {
                            signal.RejectionReason = "Insufficient balance.";
                            signal.IsExecuted = true;
                            continue;
                        }

                        var stopLossPrice = signal.Price * (1 - strategy.StopLossPercent / 100);
                        var takeProfitPrice = signal.Price * (1 + strategy.TakeProfitPercent / 100);

                        try
                        {
                            var remainsActive = await _context.Strategies
                                .Where(item => item.Id == strategy.Id)
                                .Select(item =>
                                    item.Status == StrategyStatus.Active)
                                .SingleAsync();
                            if (!remainsActive)
                            {
                                signal.IsExecuted = true;
                                continue;
                            }

                            await ExecuteTradeAsync(
                                signal.Symbol, TradeType.Buy, quantity,
                                strategy.Name, stopLossPrice, takeProfitPrice,
                                signal.Confidence, signal.Source,
                                signal.Price);
                            actionsTaken++;
                        }
                        catch (Exception ex)
                        {
                            if (ex.Message.Contains("drift", StringComparison.OrdinalIgnoreCase))
                                signal.RejectionReason = "Drift guard rejected the signal.";
                            else if (ex.Message.Contains("kill switch", StringComparison.OrdinalIgnoreCase))
                                signal.RejectionReason = "Kill switch active.";
                            else if (ex.Message.Contains("daily trade cap", StringComparison.OrdinalIgnoreCase))
                                signal.RejectionReason = "MicroTarget daily cap reached.";
                            _logger.LogWarning(ex,
                                "Auto-trade buy skipped for {Symbol} ({Strategy})",
                                signal.Symbol, strategy.Name);
                        }
                    }
                    // --- SELL SIGNAL = EXIT-ONLY (long-only spot) ---
                    else if (isSellSignal)
                    {
                        if (openTrade == null || openTrade.Type != TradeType.Buy)
                        {
                            _logger.LogInformation(
                                "Sell signal for {Symbol} ({Strategy}) ignored: no open long to close (long-only spot)",
                                signal.Symbol, strategy.Name);

                            // Paper short instead (paper only, never an order).
                            if (shortsOn && isStrategyActive)
                            {
                                if (!deskReadings.TryGetValue(signal.Symbol, out var shortReading))
                                {
                                    shortReading = await marketDesk.ReadAsync(signal.Symbol);
                                    deskReadings[signal.Symbol] = shortReading;
                                }
                                var (opened, why) = await paperShorts.TryOpenAsync(strategy, signal, shortReading);
                                signal.Reason = Clip(string.IsNullOrWhiteSpace(signal.Reason)
                                    ? (opened != null ? "Paper short: " : "") + why
                                    : signal.Reason + " | " + (opened != null ? "Paper short: " : "") + why, 500);
                                _logger.LogInformation("[Paper shorts] {Reason}", why);
                            }
                        }
                        else
                        {
                            try
                            {
                                var closedTrade = await CloseTradeAsync(openTrade.Id);
                                if (closedTrade != null)
                                    actionsTaken++;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex,
                                    "Auto-trade exit skipped for {Symbol} ({Strategy})",
                                    signal.Symbol, strategy.Name);
                            }
                        }
                    }

                    signal.IsExecuted = true;
                }
            }

            await _context.SaveChangesAsync();
            return actionsTaken;
        }

        private static string Clip(string text, int max) =>
            text.Length <= max ? text : text[..(max - 3)] + "...";

        private static string? SignalSourceFor(StrategyType type) => type switch
        {
            StrategyType.MovingAverageCross => "MA Crossover",
            StrategyType.RSI => "RSI",
            StrategyType.MACD => "MACD",
            StrategyType.BollingerBands => "Bollinger Bands",
            StrategyType.BollingerReversion => "Bollinger Reversion",
            StrategyType.Confluence => "Confluence",
            StrategyType.VolumeBreakout => "Volume Breakout",
            StrategyType.MicroTarget => "MicroTarget",
            _ => null
        };

        private static bool IsMicroTargetTrade(Trade trade) =>
            IsMicroTargetSignalSource(trade.SignalSource);

        private Task<int> CountRecentMicroTargetTradesAsync(
            int strategyId, DateTime now)
        {
            var windowStart = now.AddHours(-24);
            return _context.Trades.CountAsync(trade =>
                trade.StrategyId == strategyId &&
                (trade.Notes == null ||
                 !trade.Notes.Contains(
                     ExchangePositionImporter.ImportedUnverifiedMarker)) &&
                (trade.Status == TradeStatus.Pending ||
                 trade.Status == TradeStatus.Executed ||
                 trade.Status == TradeStatus.Closed ||
                 trade.Status == TradeStatus.StopLossHit ||
                 trade.Status == TradeStatus.TakeProfitHit) &&
                (trade.ExecutedAt ?? trade.CreatedAt) >= windowStart &&
                (trade.ExecutedAt ?? trade.CreatedAt) <= now);
        }

        public async Task<Dictionary<string, object>> GetDashboardStatsAsync()
        {
            var portfolio = await UpdatePortfolioAsync();
            var openTrades = await GetOpenTradesAsync();
            // Phase 1: StopLossHit / TakeProfitHit trades are closed too.
            // Excluding them understated closed-trade stats and made SL/TP
            // exits vanish from win-rate and P&L totals.
            var closedStatuses = new[]
            {
                TradeStatus.Closed,
                TradeStatus.StopLossHit,
                TradeStatus.TakeProfitHit
            };
            var recentTrades = await _context.Trades
                .Where(t => closedStatuses.Contains(t.Status) &&
                    (t.Notes == null ||
                     !t.Notes.Contains(
                         ExchangePositionImporter.ImportedUnverifiedMarker)))
                .OrderByDescending(t => t.ClosedAt)
                .Take(20)
                .ToListAsync();

            var totalPnL = recentTrades.Sum(t => t.ProfitLoss ?? 0);
            var winRate = recentTrades.Count > 0
                ? (double)recentTrades.Count(t => t.ProfitLoss > 0) / recentTrades.Count * 100
                : 0;

            return new Dictionary<string, object>
            {
                ["TotalEquity"] = portfolio.TotalEquity,
                ["InitialBalance"] = portfolio.InitialBalance,
                ["CurrentBalance"] = portfolio.CurrentBalance,
                ["UnrealizedPnL"] = portfolio.UnrealizedPnL,
                ["RealizedPnL"] = portfolio.RealizedPnL,
                ["TotalPnL"] = portfolio.TotalPnL,
                ["ReturnPercent"] = portfolio.ReturnPercent,
                ["OpenPositions"] = openTrades.Count,
                ["WinRate"] = winRate,
                ["TotalTrades"] = portfolio.TotalTrades,
                ["ActiveStrategies"] = await _context.Strategies
                    .CountAsync(s => s.Status == StrategyStatus.Active),
                ["RecentTrades"] = recentTrades,
                ["OpenTradeList"] = openTrades
            };
        }
    }
}
