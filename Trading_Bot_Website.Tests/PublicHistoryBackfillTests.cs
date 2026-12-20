using TradingBot.Models;
using TradingBot.Services;
using Xunit;

namespace Trading_Bot_Website.Tests;

public class PublicHistoryBackfillTests
{
    private static MarketData Day(int day, decimal close) => new()
    {
        Symbol = "BTCUSDT", Timeframe = "1d",
        Timestamp = new DateTime(2026, 11, 1).AddDays(day), Close = close, IsClosed = true
    };

    [Fact]
    public void PublicCandlesOnlyFillTimeBeforeTheFirstTestnetCandle()
    {
        var testnet = new List<MarketData> { Day(30, 100m), Day(31, 101m) };
        var pub = Enumerable.Range(0, 32).Select(d => Day(d, 1m)).ToList();

        var merged = BinancePriceFeed.MergeWithPublicHistory(testnet, pub);

        Assert.Equal(32, merged.Count);
        Assert.Equal(100m, merged[30].Close);   // testnet wins where both exist
        Assert.Equal(101m, merged[31].Close);
        Assert.True(merged.Zip(merged.Skip(1)).All(p => p.First.Timestamp < p.Second.Timestamp));
    }

    [Fact]
    public void EmptyPublicHistoryLeavesTestnetUntouched()
    {
        var testnet = new List<MarketData> { Day(30, 100m) };
        Assert.Same(testnet, BinancePriceFeed.MergeWithPublicHistory(testnet, new List<MarketData>()));
    }

    [Fact]
    public void EmptyTestnetTakesAllPublicCandles()
    {
        var pub = new List<MarketData> { Day(1, 5m), Day(0, 4m) };
        var merged = BinancePriceFeed.MergeWithPublicHistory(new List<MarketData>(), pub);
        Assert.Equal(new[] { 4m, 5m }, merged.Select(m => m.Close));
    }

    [Theory]
    [InlineData("1d", true)]
    [InlineData("1H", true)]
    [InlineData("4h", true)]
    [InlineData("15m", false)]
    [InlineData("1m", false)]
    public void OnlySlowTimeframesAreBackfilled(string tf, bool expected) =>
        Assert.Equal(expected, BinancePriceFeed.IsHistoryTimeframe(tf));

    [Fact]
    public void PublicHostIsTheKeylessMarketDataEndpoint() =>
        Assert.Equal("https://data-api.binance.vision", BinancePriceFeed.PublicMarketDataAddress);
}
