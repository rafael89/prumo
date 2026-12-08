using Microsoft.EntityFrameworkCore;
using Prumo.Application.Performance;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Performance;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Domain.Tests;

public sealed class PerformanceCalculatorTests
{
    [Fact]
    public void CalculatesWeightedAverageAndRealizedPnl()
    {
        var result = PerformanceCalculator.CalculateCostBasis([
            new(PortfolioTransactionType.Buy, 10, 100, At("2026-01-01"), FinancialDatePrecision.Exact),
            new(PortfolioTransactionType.Buy, 10, 120, At("2026-01-02"), FinancialDatePrecision.Exact),
            new(PortfolioTransactionType.Sell, 5, 150, At("2026-01-03"), FinancialDatePrecision.Exact)], 15, 110);

        Assert.Equal(1650, result.CostBasis);
        Assert.Equal(200, result.RealizedPnl);
        Assert.Equal(PerformanceCoverage.Complete, result.Coverage);
    }

    [Fact]
    public void DoesNotInventOpeningBasisForSellBeforeKnownHistory()
    {
        var result = PerformanceCalculator.CalculateCostBasis([
            new(PortfolioTransactionType.Sell, 5, 150, At("2026-01-01"), FinancialDatePrecision.Exact)], 5, 100);

        Assert.Null(result.RealizedPnl);
        Assert.Equal(PerformanceCoverage.Unavailable, result.Coverage);
    }

    [Fact]
    public void PriceReturnExcludesOtherFinancialEvents()
    {
        var result = PerformanceCalculator.PriceReturn(100, 110, DateOnly.Parse("2026-01-01"));

        Assert.Equal(0.1m, result.Value);
        Assert.Equal(PerformanceCoverage.Complete, result.Coverage);
    }

    [Fact]
    public void MissingPriceIsUnavailable()
    {
        var result = PerformanceCalculator.PriceReturn(null, 110, null);

        Assert.Null(result.Value);
        Assert.Equal(PerformanceCoverage.Unavailable, result.Coverage);
    }

    [Fact]
    public async Task Portfolio_realized_result_includes_a_sold_asset_without_a_position()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new PrumoDbContext(options);
        var portfolio = new Portfolio("Carteira");
        var asset = new Asset("TEST3", "Ativo encerrado", AssetType.Stock, null);
        var buy = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Buy, At("2026-01-01"), null, 100);
        buy.Items.Add(new(buy.Id, asset.Id, 10, 10));
        var sell = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Sell, At("2026-01-02"), null, 120);
        sell.Items.Add(new(sell.Id, asset.Id, 10, 12));
        db.AddRange(portfolio, asset, buy, sell);
        var ct = TestContext.Current.CancellationToken;
        await db.SaveChangesAsync(ct);

        var result = await new PortfolioPerformanceService(db).GetAsync(portfolio.Id, null, null, ct);

        Assert.Equal(20m, result!.RealizedPnl.Value);
        Assert.Equal(PerformanceCoverage.Complete, result.RealizedPnl.Coverage);
        Assert.Empty(result.Assets);
    }

    private static DateTimeOffset At(string date) => new(DateTime.Parse(date), TimeSpan.Zero);
}
