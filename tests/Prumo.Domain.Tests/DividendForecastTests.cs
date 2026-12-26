using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Prumo.Api.Services;
using Prumo.Application.Abstractions;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Domain.Tests;

public sealed class DividendForecastTests
{
    [RelationalFact]
    public async Task PostgreSql_income_query_preserves_sao_paulo_month_boundaries()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = 0;
        await PostgresReadTest.RunAsync(async db =>
        {
            var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
            var month = CurrentMonthDate(1).AddMonths(-1);
            var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
            var startDate = month.ToDateTime(TimeOnly.MinValue);
            var endDate = month.AddMonths(1).ToDateTime(TimeOnly.MinValue);
            var start = new DateTimeOffset(startDate, zone.GetUtcOffset(startDate)).ToUniversalTime();
            var end = new DateTimeOffset(endDate, zone.GetUtcOffset(endDate)).ToUniversalTime();
            AddIncome(db, portfolio.Id, asset.Id, 1000, start.AddSeconds(-1));
            AddIncome(db, portfolio.Id, asset.Id, 20, start);
            // PostgreSQL stores microseconds; avoid sub-microsecond rounding at the boundary.
            AddIncome(db, portfolio.Id, asset.Id, 30, end.AddSeconds(-1));
            AddIncome(db, portfolio.Id, asset.Id, 2000, end);
            AddAnalyzedFiiNotice(db, asset, 1m, month.AddMonths(-1), month.AddMonths(-1), start.AddDays(-1));
            await db.SaveChangesAsync(ct);

            commands = 0;
            var result = await new DividendForecastService(db).GetAsync(portfolio.Id, ct, month);

            Assert.NotNull(result);
            Assert.Equal(month, result.ReferenceMonth);
            Assert.Equal(50m, result.EstimatedMonthlyAmount);
            Assert.Equal(month.AddMonths(1).AddDays(-1), Assert.Single(result.Items).PaymentDate);
            Assert.Equal(5, commands);

            var baseDate = month.AddYears(-2);
            AddAnalyzedFiiNotice(db, asset, 2m, month.AddDays(10), baseDate, start);
            db.PortfolioPositionQuantities.AddRange(
                new PortfolioPositionQuantity(portfolio.Id, asset.Id, LocalNoon(baseDate.AddDays(-1)), 3),
                new PortfolioPositionQuantity(portfolio.Id, asset.Id, LocalNoon(baseDate).AddHours(11), 7),
                new PortfolioPositionQuantity(portfolio.Id, asset.Id, LocalNoon(baseDate.AddDays(1)), 99));
            await db.SaveChangesAsync(ct);
            commands = 0;
            var withHistory = await new DividendForecastService(db).GetAsync(portfolio.Id, ct, month);
            Assert.Equal(14m, withHistory!.EstimatedMonthlyAmount);
            Assert.Equal(6, commands);

            var empty = new Portfolio("Vazia");
            db.Portfolios.Add(empty);
            await db.SaveChangesAsync(ct);
            commands = 0;
            var emptyResult = await new DividendForecastService(db).GetAsync(empty.Id, ct, month);
            Assert.Empty(emptyResult!.Items);
            Assert.Equal(2, commands);
            Assert.Null(await new DividendForecastService(db).GetAsync(Guid.NewGuid(), ct, month));
        }, _ => commands++);
    }

    [Theory]
    [InlineData(AssetClass.Fii)]
    [InlineData(AssetClass.BrazilianStock)]
    public async Task Parsed_document_is_reused_between_months_and_refreshed_when_the_file_changes(AssetClass assetClass)
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, assetClass, 10);
        var month = CurrentMonthDate(1).AddMonths(-1);
        var payment = month.AddDays(19);
        var isFii = assetClass == AssetClass.Fii;
        AddDownloadedDocument(db, asset, isFii ? DocumentType.Other : DocumentType.RelevantFact, LocalNoon(month),
            isFii ? "Aviso aos Cotistas - Estruturado" : "Aviso aos Acionistas", isFii ? "Rendimentos e Amortizações" : null);
        await db.SaveChangesAsync(ct);

        var text = isFii ? $"Valor do provento: 1,00\nData do pagamento: {payment:dd/MM/yyyy}"
            : $"Dividendos: R$ 1,00 por ação. Pagamento em {payment:dd/MM/yyyy}.";
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        var storage = new MemoryStorage(text);
        var service = new DividendForecastService(db, storage, new TextExtractor(), cache);

        Assert.Equal(10m, (await service.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);
        Assert.Equal(0m, (await service.GetAsync(portfolio.Id, ct, month.AddMonths(1)))!.EstimatedMonthlyAmount);
        Assert.Equal(1, storage.ReadCount);

        db.Documents.Single().MarkDownloaded("memory://distribution", "revised-distribution-hash");
        await db.SaveChangesAsync(ct);
        var revisedStorage = new MemoryStorage(text.Replace("1,00", "2,00", StringComparison.Ordinal));
        var revisedService = new DividendForecastService(db, revisedStorage, new TextExtractor(), cache);
        Assert.Equal(20m, (await revisedService.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);
        Assert.Equal(1, revisedStorage.ReadCount);
    }

    [Fact]
    public async Task New_analysis_updates_fii_result_without_reading_the_same_pdf_again()
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 10);
        var month = CurrentMonthDate(1).AddMonths(-1);
        AddDownloadedDocument(db, asset, DocumentType.Other, LocalNoon(month),
            "Aviso aos Cotistas - Estruturado", "Rendimentos e Amortizações");
        await db.SaveChangesAsync(ct);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        var storage = new MemoryStorage("Aviso sem valor estruturado");
        var service = new DividendForecastService(db, storage, new TextExtractor(), cache);
        Assert.Equal(0m, (await service.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);

        var document = await db.Documents.SingleAsync(ct);
        var summary = $"Rendimentos de R$ 2,00 por cota. Pagamento em {month.AddDays(10):dd/MM/yyyy}.";
        db.DocumentAnalyses.Add(new(Guid.NewGuid(), document.Id, "test", "v1", AnalysisImportance.Informative,
            AnalysisClassification.Distribution, false, SuggestedAction.NoAction, summary, "Impacto", "Impacto", [asset.Ticker], 1, "{}"));
        await db.SaveChangesAsync(ct);

        Assert.Equal(20m, (await service.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);
        Assert.Equal(1, storage.ReadCount);
    }

    [Fact]
    public async Task Concurrent_requests_parse_a_shared_document_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<PrumoDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new PrumoDbContext(options);
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 10);
        var month = CurrentMonthDate(1).AddMonths(-1);
        AddDownloadedDocument(db, asset, DocumentType.Other, LocalNoon(month),
            "Aviso aos Cotistas - Estruturado", "Rendimentos e Amortizações");
        await db.SaveChangesAsync(ct);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        var storage = new MemoryStorage($"Valor do provento: 1,00\nData do pagamento: {month.AddDays(10):dd/MM/yyyy}");
        var extractor = new PausedExtractor();
        async Task<decimal> Request(CancellationToken token)
        {
            await using var context = new PrumoDbContext(options);
            var service = new DividendForecastService(context, storage, extractor, cache);
            return (await service.GetAsync(portfolio.Id, token, month))!.EstimatedMonthlyAmount;
        }
        var first = Request(ct);
        await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var others = Enumerable.Range(0, 5).Select(_ => Request(ct)).ToArray();
        extractor.Resume.SetResult();
        Assert.All(await Task.WhenAll(others.Append(first)), amount => Assert.Equal(10m, amount));
        Assert.Equal(1, storage.ReadCount);
    }

    private sealed class PausedExtractor : IPdfTextExtractor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PdfTextExtractionResult> ExtractAsync(Stream pdf, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return await new TextExtractor().ExtractAsync(pdf, cancellationToken);
        }
    }

    [Fact]
    public async Task Failed_extraction_can_be_retried_without_changing_the_file()
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 10);
        var month = CurrentMonthDate(1).AddMonths(-1);
        AddDownloadedDocument(db, asset, DocumentType.Other, LocalNoon(month),
            "Aviso aos Cotistas - Estruturado", "Rendimentos e Amortizações");
        await db.SaveChangesAsync(ct);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        var storage = new MemoryStorage($"Valor do provento: 1,00\nData do pagamento: {month.AddDays(10):dd/MM/yyyy}");
        var failed = new DividendForecastService(db, storage, new FailedExtractor(), cache);
        var recovered = new DividendForecastService(db, storage, new TextExtractor(), cache);
        Assert.Equal(0m, (await failed.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);
        Assert.Equal(10m, (await recovered.GetAsync(portfolio.Id, ct, month))!.EstimatedMonthlyAmount);
        Assert.Equal(2, storage.ReadCount);
    }

    [Fact]
    public async Task Identical_stock_files_share_extraction_but_keep_distinct_document_metadata()
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 10);
        var month = CurrentMonthDate(1).AddMonths(-1);
        foreach (var day in new[] { 1, 2 })
            AddDownloadedDocument(db, asset, DocumentType.RelevantFact, LocalNoon(month.AddDays(day)), "Aviso aos Acionistas");
        await db.SaveChangesAsync(ct);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        var storage = new MemoryStorage($"Dividendos: R$ 1,00 por ação. Pagamento em {month.AddDays(19):dd/MM/yyyy}.");
        var service = new DividendForecastService(db, storage, new TextExtractor(), cache);
        var result = await service.GetAsync(portfolio.Id, ct, month);
        Assert.Equal(10m, result!.EstimatedMonthlyAmount);
        Assert.Equal(LocalNoon(month.AddDays(2)), Assert.Single(result.Items).ReferenceDate);
        Assert.Equal(1, storage.ReadCount);
    }

    [Fact]
    public async Task Official_shareholder_notice_is_not_replaced_by_a_newer_market_communication()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"Dividendos: R$ 9,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1), "Comunicado ao Mercado");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(100m, result!.EstimatedMonthlyAmount);
        Assert.Equal("Aviso aos Acionistas", Assert.Single(result.Items).Source);
    }

    [Theory]
    [InlineData("Fato Relevante")]
    [InlineData("Comunicado ao Mercado")]
    [InlineData(null)]
    public async Task Non_notice_stock_documents_are_not_used_even_with_explicit_values(string? category)
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        var text = $"Dividendos: R$ 1,00 por ação. JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.";
        AddDistribution(db, asset, text, DateTimeOffset.UtcNow.AddDays(-1), category);
        db.Documents.Local.Single().MarkDownloaded("memory://non-notice", "non-notice");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(text), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(0m, result!.EstimatedMonthlyAmount);
        Assert.Null(Assert.Single(result.Items).PaymentDate);
    }

    [Fact]
    public async Task Shareholder_notice_without_a_file_or_event_uses_its_persisted_analysis()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        db.InvestmentEvents.RemoveRange(db.InvestmentEvents.Local.ToList());
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(150m, result!.EstimatedMonthlyAmount);
        Assert.Equal(2, Assert.Single(result.Items).Components!.Count);
    }

    [Fact]
    public async Task Future_stock_month_sums_received_announcements_but_excludes_future_publications()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var month = CurrentMonthDate(1).AddMonths(1);
        var date = month.AddDays(14);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddDistribution(db, asset, $"Dividendos: R$ 9,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(150m, result!.EstimatedMonthlyAmount);
        Assert.Equal(date, Assert.Single(result.Items).PaymentDate);
    }

    [Fact]
    public async Task Duplicate_announcement_without_base_date_does_not_add_another_payment()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Data-base: {date.AddDays(-10):dd/MM/yyyy}. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);
        Assert.Equal(50m, result!.EstimatedMonthlyAmount);
        Assert.Single(Assert.Single(result.Items).Components!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Different_base_dates_preserve_separate_payments_on_the_same_day(bool hasFirstQuantity)
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 120);
        var date = CurrentMonthDate(20).AddMonths(-1);
        if (hasFirstQuantity)
            db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(date.AddDays(-10)), 100));
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(date.AddDays(-5)), 100));
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Data-base: {date.AddDays(-10):dd/MM/yyyy}. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"JCP: R$ 0,25 por ação. Data-base: {date.AddDays(-5):dd/MM/yyyy}. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken, date);
        Assert.Equal(hasFirstQuantity ? 75m : 85m, result!.EstimatedMonthlyAmount);
        var components = Assert.Single(result.Items).Components!;
        Assert.Equal(2, components.Count);
        Assert.Equal(hasFirstQuantity ? 50m : 60m, Assert.Single(components, x => x.AmountPerShare == 0.50m).EstimatedAmount);
        Assert.Equal(25m, Assert.Single(components, x => x.AmountPerShare == 0.25m).EstimatedAmount);
    }

    [Fact]
    public async Task Stock_dividends_and_net_jcp_from_one_document_are_summed_once()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. JCP: valor bruto por ação R$ 0,50. Valor líquido por ação R$ 0,425. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddIncome(db, portfolio.Id, asset.Id, 142.50m, LocalNoon(CurrentMonthDate(1)));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(142.50m, result!.EstimatedMonthlyAmount);
        var item = Assert.Single(result.Items);
        Assert.Equal(date, item.PaymentDate);
        Assert.Equal(2, item.Components!.Count);
        Assert.Contains("JCP (líquido)", item.Source);
    }

    [Fact]
    public async Task Stock_payments_from_separate_documents_keep_dates_and_sum_the_month()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var dividendDate = CurrentMonthDate(10);
        var jcpDate = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. Pagamento em {dividendDate:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"JCP bruto: R$ 0,50 por ação. Pagamento em {jcpDate:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddDistribution(db, asset, $"JCP: R$ 9,00 por ação. Pagamento em {jcpDate.AddMonths(1):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(150m, result!.EstimatedMonthlyAmount);
        Assert.Equal(new[] { dividendDate, jcpDate }, result.Items.Select(x => x.PaymentDate!.Value));
        Assert.Contains("JCP (bruto)", result.Items[1].Source);
    }

    [Fact]
    public async Task Repeated_and_revised_stock_announcements_do_not_double_count()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-3));
        AddDistribution(db, asset, $"Dividendos: R$ 1,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        AddDistribution(db, asset, $"Dividendos: R$ 1,10 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(160m, result!.EstimatedMonthlyAmount);
        Assert.Equal(2, Assert.Single(result.Items).Components!.Count);
    }

    [Fact]
    public async Task Original_document_replaces_its_analysis_without_losing_other_documents()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 100);
        var date = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos: R$ 2,00 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        var document = db.Documents.Local.Single();
        document.MarkDownloaded("memory://stock", "stock-hash");
        AddDistribution(db, asset, $"JCP: R$ 0,50 por ação. Pagamento em {date:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage($"Dividendos: R$ 1,00 por ação. Pagamento em {date:dd/MM/yyyy}."), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(150m, result!.EstimatedMonthlyAmount);
        Assert.Equal(2, Assert.Single(result.Items).Components!.Count);
    }

    [Fact]
    public async Task Historical_income_uses_sao_paulo_daylight_saving_offset()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 10);
        var month = new DateOnly(2018, 2, 1);
        AddIncome(db, portfolio.Id, asset.Id, 10, new DateTimeOffset(2018, 2, 1, 0, 0, 0, TimeSpan.FromHours(-2)));
        AddIncome(db, portfolio.Id, asset.Id, 900, new DateTimeOffset(2018, 3, 1, 0, 0, 0, TimeSpan.FromHours(-3)));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(10m, result!.EstimatedMonthlyAmount);
        Assert.Equal(month, result.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Requested_past_month_reads_old_documents_and_excludes_other_months()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var month = CurrentMonthDate(1).AddMonths(-12);
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(month.AddDays(-1)), 100));
        AddAnalyzedFiiNotice(db, asset, 0.75m, month.AddDays(14), month.AddDays(-1), LocalNoon(month.AddDays(-1)));
        AddAnalyzedFiiNotice(db, asset, 1.25m, CurrentMonthDate(20), CurrentMonthDate(1), DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(month, result!.ReferenceMonth);
        Assert.Equal(75m, result.EstimatedMonthlyAmount);
        Assert.Equal(month.AddDays(14), result.Items[0].PaymentDate);
        Assert.Equal("Aviso aos Cotistas", result.Items[0].Source);
    }

    [Fact]
    public async Task Requested_past_month_reads_old_analyzed_distribution()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var month = CurrentMonthDate(1).AddMonths(-12);
        AddDistribution(db, asset, $"R$ 0,80 por cota. Pagamento em {month.AddDays(10):dd/MM/yyyy}.", LocalNoon(month.AddDays(-1)));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(80m, result!.EstimatedMonthlyAmount);
        Assert.Equal("Documento analisado", result.Items[0].Source);
        Assert.Equal(month.AddDays(10), result.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Requested_future_month_uses_announced_payment_without_projecting_other_months()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var month = CurrentMonthDate(1).AddMonths(6);
        AddDistribution(db, asset, $"R$ 1,10 por cota. Pagamento em {month.AddDays(10):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = new DividendForecastService(db);

        var result = await service.GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);
        var empty = await service.GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month.AddMonths(1));

        Assert.Equal(month, result!.ReferenceMonth);
        Assert.Equal(110m, result.EstimatedMonthlyAmount);
        Assert.Equal(0m, empty!.EstimatedMonthlyAmount);
        Assert.Null(empty.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Requested_past_month_income_respects_local_month_boundaries_and_portfolio()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 10);
        var month = CurrentMonthDate(1).AddMonths(-12);
        var start = new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-3));
        var end = start.AddMonths(1);
        var other = new Portfolio("Outra");
        db.Portfolios.Add(other);
        AddIncome(db, portfolio.Id, asset.Id, 900, start.AddSeconds(-1));
        AddIncome(db, portfolio.Id, asset.Id, 10, start);
        AddIncome(db, portfolio.Id, asset.Id, 20, end.AddSeconds(-1));
        AddIncome(db, portfolio.Id, asset.Id, 900, end);
        AddIncome(db, other.Id, asset.Id, 900, start);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(30m, result!.EstimatedMonthlyAmount);
        Assert.Equal(month.AddMonths(1).AddDays(-1), result.Items[0].PaymentDate);
        Assert.Equal("Rendimento registrado", result.Items[0].Source);
    }

    [Fact]
    public async Task Explicit_distribution_uses_current_quantity_and_does_not_add_past_income_again()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        AddIncome(db, portfolio.Id, asset.Id, 80, DateTimeOffset.UtcNow.AddDays(-35));
        AddIncome(db, portfolio.Id, asset.Id, 90, DateTimeOffset.UtcNow.AddDays(-5));
        AddDistribution(db, asset, $"Rendimento de R$ 0,95 por cota. Pagamento em {CurrentMonthDate(20):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(95m, result.EstimatedMonthlyAmount);
        Assert.Single(result.Items);
        Assert.Equal("Documento analisado", result.Items[0].Source);
        Assert.Equal("https://source/distribution", result.Items[0].DocumentUrl);
    }

    [Fact]
    public async Task Only_current_month_income_from_the_requested_portfolio_is_included()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 10);
        // The service excludes future income, so use a date that has already occurred even on the first day of the month.
        var paymentDate = CurrentMonthDate(1);
        var occurredAt = new DateTimeOffset(paymentDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-3));
        var other = new Portfolio("Outra");
        db.Portfolios.Add(other);
        AddIncome(db, portfolio.Id, asset.Id, 40, LocalNoon(CurrentMonthDate(10).AddMonths(-1)));
        AddIncome(db, other.Id, asset.Id, 900, occurredAt);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var first = await new DividendForecastService(db).GetAsync(portfolio.Id, CancellationToken.None);
        Assert.Single(first!.Items);
        Assert.Null(first.Items[0].EstimatedMonthlyAmount);

        AddIncome(db, portfolio.Id, asset.Id, 60, occurredAt);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var second = await new DividendForecastService(db).GetAsync(portfolio.Id, CancellationToken.None);
        Assert.Equal(60m, second!.EstimatedMonthlyAmount);
        Assert.Equal(paymentDate, second.Items[0].PaymentDate);
        Assert.Equal("Rendimento registrado", second.Items[0].Source);
    }

    [Fact]
    public async Task Distribution_without_explicit_per_unit_value_does_not_reuse_old_amount()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        AddDistribution(db, asset, "R$ 0,90 por cota", DateTimeOffset.UtcNow.AddDays(-20));
        AddDistribution(db, asset, "Distribuição suspensa", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, CancellationToken.None);

        Assert.Single(result!.Items);
        Assert.Null(result.Items[0].EstimatedMonthlyAmount);
        Assert.Equal(0, result.EstimatedMonthlyAmount);
    }

    [Fact]
    public async Task Ambiguous_document_values_are_not_projected()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        AddDistribution(db, asset, "R$ 0,80 por cota antes e R$ 0,95 por cota agora", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Single(result!.Items);
        Assert.Null(result.Items[0].EstimatedMonthlyAmount);
    }

    [Fact]
    public async Task Includes_every_asset_and_only_sums_values_with_evidence()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var other = new Asset("OTHER3", "Sem histórico", AssetType.Stock, null);
        db.Assets.Add(other);
        db.PortfolioPositions.Add(new PortfolioPosition(portfolio.Id, other.Id, 10, 10, 10));
        AddDistribution(db, asset, $"R$ 1,20 por cota. Pagamento em {CurrentMonthDate(20):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, result!.Items.Count);
        Assert.Equal(120m, result.EstimatedMonthlyAmount);
        Assert.Null(result.Items.Single(x => x.AssetId == other.Id).EstimatedMonthlyAmount);
    }

    [Fact]
    public async Task Current_month_payment_dates_sort_before_assets_without_a_date()
    {
        await using var db = CreateDb();
        var (portfolio, later) = await Seed(db, AssetClass.Fii, 100);
        var earlier = new Asset("EARLY11", "Pagamento antes", AssetType.Fii, null);
        var sameDate = new Asset("TIE11", "Mesmo dia", AssetType.Fii, null);
        var unknown = new Asset("UNKNOWN3", "Sem data", AssetType.Stock, null);
        db.Assets.AddRange(earlier, sameDate, unknown);
        db.PortfolioPositions.AddRange(new PortfolioPosition(portfolio.Id, earlier.Id, 10, 10, 10), new PortfolioPosition(portfolio.Id, sameDate.Id, 10, 10, 10), new PortfolioPosition(portfolio.Id, unknown.Id, 10, 10, 10));
        var month = CurrentMonthDate(1);
        AddDistribution(db, later, $"R$ 1,00 por cota. Pagamento em {month.AddDays(14):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddDistribution(db, earlier, $"R$ 2,00 por cota. Data de pagamento: {month.AddDays(7):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        AddDistribution(db, sameDate, $"R$ 1,00 por cota. Pagamento em {month.AddDays(14):dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { earlier.Id, later.Id, sameDate.Id, unknown.Id }, result!.Items.Select(x => x.AssetId));
        Assert.Equal(month.AddDays(7), result.Items[0].PaymentDate);
        Assert.Equal(month.AddDays(14), result.Items[1].PaymentDate);
        Assert.Equal(month.AddDays(14), result.Items[2].PaymentDate);
        Assert.Null(result.Items[3].PaymentDate);
    }

    [Fact]
    public async Task Current_month_payment_date_is_kept_even_when_it_has_passed()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var payment = CurrentMonthDate(1);
        AddDistribution(db, asset, $"Data-base: {payment.AddDays(10):dd/MM/yyyy}. R$ 1,00 por cota. Pagamento em {payment:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-2));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(payment, result!.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Next_month_fii_payment_does_not_enter_the_current_month_total()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var nextMonth = CurrentMonthDate(20).AddMonths(1);
        AddDistribution(db, asset, $"R$ 1,00 por cota. Pagamento em {nextMonth:dd/MM/yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(CurrentMonthDate(1), result!.ReferenceMonth);
        Assert.Equal(0m, result.EstimatedMonthlyAmount);
        Assert.Null(result.Items[0].PaymentDate);
        Assert.Null(result.Items[0].EstimatedMonthlyAmount);
    }

    [Fact]
    public async Task Structured_fnet_notice_provides_amount_and_payment_date_without_ai_events()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 100);
        var payment = CurrentMonthDate(20);
        var document = new Document(asset.Id, DocumentType.Other, DateTimeOffset.UtcNow.AddDays(-1), "FNET", "1320634",
            "https://fnet.bmfbovespa.com.br/fnet/publico/exibirDocumento?id=1320634&cvm=true", Guid.NewGuid().ToString(),
            sourceCategory: "Aviso aos Cotistas - Estruturado", sourceType: "Rendimentos e Amortizações");
        document.MarkDownloaded("memory://notice", "test-hash");
        db.Documents.Add(document);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var text = $"Valor do provento (R$/unidade) | 0,09 |\nData do pagamento | {payment:dd/MM/yyyy} |";

        var result = await new DividendForecastService(db, new MemoryStorage(text), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(9m, result!.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
        Assert.Equal("Aviso aos Cotistas", result.Items[0].Source);
        Assert.Equal(document.SourceUrl, result.Items[0].DocumentUrl);
    }

    [Fact]
    public async Task Fii_notice_uses_persisted_analysis_after_the_document_file_is_removed()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 137);
        var payment = CurrentMonthDate(20);
        var document = new Document(asset.Id, DocumentType.Other, DateTimeOffset.UtcNow.AddDays(-1), "FNET", "notice-1",
            "https://fnet.bmfbovespa.com.br/fnet/publico/exibirDocumento?id=1&cvm=true", Guid.NewGuid().ToString(),
            sourceCategory: "Aviso aos Cotistas - Estruturado", sourceType: "Rendimentos e Amortizações");
        var summary = $"O fundo anunciou rendimentos no valor de R$ 0,81 por cota, com pagamento programado para {payment:dd/MM/yyyy}.";
        var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test-v1", AnalysisImportance.Informative,
            AnalysisClassification.Distribution, false, SuggestedAction.NoAction, summary, "Impacto", "Impacto",
            new[] { asset.Ticker }, 1, "{}");
        db.Documents.Add(document);
        db.DocumentAnalyses.Add(analysis);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(110.97m, result!.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
        Assert.Equal(document.SourceUrl, result.Items[0].DocumentUrl);
    }

    [Fact]
    public async Task Distinct_fii_notices_in_the_same_month_show_only_the_latest_notice()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 150);
        var month = new DateOnly(2025, 8, 1);
        var payment = new DateOnly(2025, 8, 25);
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(month), 100));
        AddAnalyzedFiiNotice(db, asset, 0.50m, new DateOnly(2025, 8, 10), month, LocalNoon(month));
        var secondBaseDate = new DateOnly(2025, 8, 15);
        AddAnalyzedFiiNotice(db, asset, 0.75m, payment, secondBaseDate, LocalNoon(secondBaseDate));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Single(result!.Items);
        Assert.Equal(75m, result.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
        Assert.Equal("Aviso aos Cotistas", result.Items[0].Source);
    }

    [Fact]
    public async Task Revised_fii_notice_replaces_the_earlier_notice_for_the_same_base_date()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 150);
        var baseDate = new DateOnly(2025, 8, 15);
        var payment = new DateOnly(2025, 8, 22);
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(baseDate), 100));
        AddAnalyzedFiiNotice(db, asset, 0.80m, payment.AddDays(-1), baseDate, LocalNoon(baseDate));
        AddAnalyzedFiiNotice(db, asset, 1.00m, payment, baseDate, LocalNoon(baseDate.AddDays(3)));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, payment);

        Assert.Single(result!.Items);
        Assert.Equal(100m, result.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Official_fii_notice_takes_priority_over_analyzed_event()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 150);
        var baseDate = new DateOnly(2025, 8, 15);
        var payment = new DateOnly(2025, 8, 22);
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(baseDate), 100));
        AddAnalyzedFiiNotice(db, asset, 1.00m, payment, baseDate, LocalNoon(baseDate));
        AddDistribution(db, asset, $"R$ 0,80 por cota. Pagamento em {payment:dd/MM/yyyy}.", LocalNoon(baseDate.AddDays(3)));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(""), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, payment);

        Assert.Single(result!.Items);
        Assert.Equal(100m, result.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
        Assert.Equal("Aviso aos Cotistas", result.Items[0].Source);
    }

    [Fact]
    public async Task Stock_dividend_document_provides_current_month_payment_without_income_history()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 25);
        var payment = CurrentMonthDate(20);
        var document = new Document(asset.Id, DocumentType.Communication, DateTimeOffset.UtcNow.AddDays(-1), "CVM", "1551317",
            "https://www.rad.cvm.gov.br/ENET/frmDownloadDocumento.aspx?numProtocolo=1551317", Guid.NewGuid().ToString(), sourceCategory: "Aviso aos Acionistas");
        document.MarkDownloaded("memory://stock", "stock-hash");
        db.Documents.Add(document);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var text = $"Dividendos intercalares. Valor por ação: R$ 1,98328466981. Data de pagamento: {payment:dd.MM.yyyy}.";

        var result = await new DividendForecastService(db, new MemoryStorage(text), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(49.58m, result!.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
        Assert.Equal("Aviso aos Acionistas", result.Items[0].Source);
    }

    [Fact]
    public async Task Stock_dividend_event_is_used_when_stored_document_is_unavailable()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 25);
        var payment = CurrentMonthDate(20);
        AddDistribution(db, asset, $"Dividendos de R$ 1,98328466981 por ação. Data de pagamento: {payment:dd.MM.yyyy}.", DateTimeOffset.UtcNow.AddDays(-1));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(49.58m, result!.EstimatedMonthlyAmount);
        Assert.Equal(payment, result.Items[0].PaymentDate);
    }

    [Fact]
    public async Task Previous_month_stock_dividend_is_excluded()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 25);
        var paid = CurrentMonthDate(20).AddMonths(-1);
        AddDistribution(db, asset, $"Dividendos de R$ 1,98328466981 por ação. Data de pagamento: {paid:dd.MM.yyyy}.", DateTimeOffset.UtcNow.AddDays(-30));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, TestContext.Current.CancellationToken);

        Assert.Equal(0m, result!.EstimatedMonthlyAmount);
        Assert.Null(result.Items[0].PaymentDate);
        Assert.Null(result.Items[0].EstimatedMonthlyAmount);
        Assert.Equal("Sem pagamento informado neste mês", result.Items[0].Source);
    }

    [Fact]
    public async Task Xpml_notice_uses_the_held_ticker_instead_of_subscription_receipts()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 190, "XPML11");
        var month = CurrentMonthDate(1).AddMonths(-1);
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(month.AddDays(16)), 190));
        var payment = month.AddDays(24);
        AddDownloadedDocument(db, asset, DocumentType.Other, LocalNoon(month.AddDays(16)),
            "Aviso aos Cotistas - Estruturado", "Rendimentos e Amortizações");
        var text = $"""
            CodNegociacao: XPML11
            Data-base: {month.AddDays(16):dd/MM/yyyy}
            Valor do provento (R$/unidade) | 0,8 |
            Data do pagamento | {payment:dd/MM/yyyy} |
            CodNegociacao: XPML13
            Valor do provento (R$/unidade) | 0,74315885073 |
            Data do pagamento | {payment:dd/MM/yyyy} |
            CodNegociacao: XPML15
            Valor do provento (R$/unidade) | 0,19706112005 |
            Data do pagamento | {payment:dd/MM/yyyy} |
            """;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(text), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        Assert.Equal(152m, result!.EstimatedMonthlyAmount);
        Assert.Equal(payment, Assert.Single(result.Items).PaymentDate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Taesa_unit_receives_the_announced_dividend_and_estimated_net_jcp(bool hasQuantityHistory)
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, hasQuantityHistory ? 300 : 400, "TAEE11");
        var month = new DateOnly(2026, 11, 1);
        if (hasQuantityHistory)
            db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(new DateOnly(2026, 8, 14)), 400));
        AddDownloadedDocument(db, asset, DocumentType.Other, LocalNoon(new DateOnly(2026, 8, 11)), "Aviso aos Acionistas");
        const string text = """
            Total dividendos intercalares (R$) | Dividendos intercalares por ação TAEE3/TAEE4 (R$) | Dividendos intercalares por Unit TAEE11 (R$)
            R$ 82.942.850,32 | R$ 0,08025458488 | R$ 0,24076375464
            Total juros sobre capital próprio (R$) | Juros sobre capital próprio por ação TAEE3/TAEE4 (R$) | Juros sobre capital próprio por Unit TAEE11 (R$)
            R$ 123.838.599,86 | R$ 0,11982485996 | R$ 0,35947457988
            O pagamento dos dividendos intercalares e JCP ocorrerá no dia 26 de novembro de 2026, com base na posição acionária do dia 14 de agosto de 2026.
            Do JCP será deduzido o Imposto de Renda na Fonte.
            """;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new DividendForecastService(db, new MemoryStorage(text), new TextExtractor())
            .GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);

        var item = Assert.Single(result!.Items);
        Assert.Equal(new DateOnly(2026, 11, 26), item.PaymentDate);
        Assert.Equal(214.94m, item.EstimatedMonthlyAmount);
        Assert.Equal(214.94m, result.EstimatedMonthlyAmount);
        Assert.Equal("https://source/distribution", item.DocumentUrl);
        Assert.Collection(item.Components!,
            dividend =>
            {
                Assert.Equal("Dividendos", dividend.Type);
                Assert.Equal(0.24076375464m, dividend.AmountPerShare);
                Assert.Equal(96.31m, dividend.EstimatedAmount);
                Assert.Equal(item.DocumentUrl, dividend.DocumentUrl);
            },
            jcp =>
            {
                Assert.Equal("JCP", jcp.Type);
                Assert.Equal(118.63m, jcp.EstimatedAmount);
                Assert.Equal("EstimatedNet", jcp.AmountBasis);
                Assert.Equal(0.35947457988m, jcp.GrossAmountPerShare);
                Assert.Equal(0.35947457988m * 0.825m, jcp.AmountPerShare);
                Assert.Equal(item.DocumentUrl, jcp.DocumentUrl);
            });
    }

    [Fact]
    public async Task Single_extraordinary_dividend_uses_the_B3_date_and_position_from_the_analysis()
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, 300, "PETR4");
        var ct = TestContext.Current.CancellationToken;
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(new(2026, 11, 26)), 200));
        db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(new(2026, 12, 8)), 300));
        AddDistribution(db, asset, """
            Remuneração extraordinária de R$ 15,60 bilhões, equivalente a R$ 1,21035949 por ação ordinária e preferencial,
            integralmente sob a forma de dividendos intercalares. O pagamento será realizado em parcela única no dia
            23 de dezembro de 2026 para os acionistas negociados na B3 (com data base em 07 de dezembro de 2026
            e negociação ex-direitos a partir de 08 de dezembro de 2026) e a partir de 31 de dezembro de 2026 para os detentores de ADRs na NYSE.
            """, LocalNoon(new(2026, 11, 23)), "Fato Relevante");
        db.InvestmentEvents.Local.Single().AffectedAssets.Clear();
        await db.SaveChangesAsync(ct);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, ct, new(2026, 12, 1));
        var item = Assert.Single(result!.Items);
        Assert.Equal(new DateOnly(2026, 12, 23), item.PaymentDate);
        Assert.Equal(1.21035949m, Assert.Single(item.Components!).AmountPerShare);
        Assert.Equal(242.07m, result.EstimatedMonthlyAmount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Petrobras_relevant_fact_assigns_each_installment_to_its_payment_month(bool hasQuantityHistory)
    {
        await using var db = CreateDb();
        var (portfolio, asset) = await Seed(db, AssetClass.BrazilianStock, hasQuantityHistory ? 300 : 200, "PETR4");
        var month = new DateOnly(2026, 11, 1);
        if (hasQuantityHistory)
            db.PortfolioPositionQuantities.Add(new(portfolio.Id, asset.Id, LocalNoon(new DateOnly(2026, 8, 21)), 200));
        AddDownloadedDocument(db, asset, DocumentType.RelevantFact, LocalNoon(new DateOnly(2026, 8, 6)), "Fato Relevante");
        const string text = """
            Data base: Para ações negociadas na B3, a data base será em 21 de agosto de 2026.
            Valor total de R$ 1,34814262 por ação ordinária e preferencial em circulação:
            (i) a primeira parcela, no valor de R$ 0,67407131 por ação ordinária e preferencial, será paga em 23 de novembro de 2026, integralmente sob a forma de juros sobre capital próprio.
            (ii) a segunda parcela, no valor de R$ 0, 67407131 por ação ordinária e preferencial, será paga em 21 de dezembro de 2026, sendo 0,47156696 sob a forma de dividendos e 0,20250435 sob a forma de juros sobre capital próprio.
            Os valores estarão sujeitos à incidência de imposto de renda.
            Para ADRs os pagamentos ocorrem em 01 de dezembro e 29 de dezembro de 2026.
            """;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = new DividendForecastService(db, new MemoryStorage(text), new TextExtractor());
        var november = await service.GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month);
        var december = await service.GetAsync(portfolio.Id, TestContext.Current.CancellationToken, month.AddMonths(1));

        var novemberPayment = Assert.Single(november!.Items);
        Assert.Equal(new DateOnly(2026, 11, 23), novemberPayment.PaymentDate);
        var novemberJcp = Assert.Single(novemberPayment.Components!);
        Assert.Equal("JCP", novemberJcp.Type);
        Assert.Equal("https://source/distribution", novemberJcp.DocumentUrl);
        Assert.Equal(0.67407131m, novemberJcp.GrossAmountPerShare);
        Assert.Equal(111.22m, novemberJcp.EstimatedAmount);
        Assert.Equal(111.22m, november.EstimatedMonthlyAmount);
        var decemberPayment = Assert.Single(december!.Items);
        Assert.Equal(new DateOnly(2026, 12, 21), decemberPayment.PaymentDate);
        Assert.Equal(127.72m, december.EstimatedMonthlyAmount);
        Assert.Collection(decemberPayment.Components!,
            dividend =>
            {
                Assert.Equal("Dividendos", dividend.Type);
                Assert.Equal(0.47156696m, dividend.AmountPerShare);
                Assert.Equal(94.31m, dividend.EstimatedAmount);
            },
            jcp =>
            {
                Assert.Equal("JCP", jcp.Type);
                Assert.Equal(0.20250435m, jcp.GrossAmountPerShare);
                Assert.Equal(33.41m, jcp.EstimatedAmount);
            });
    }

    [Theory]
    [InlineData(AssetClass.Fii, true, 200)]
    [InlineData(AssetClass.Fii, false, 200)]
    [InlineData(AssetClass.BrazilianStock, false, 200)]
    [InlineData(AssetClass.BrazilianStock, false, 0)]
    public async Task Missing_base_date_quantity_preserves_announcements_and_recorded_income(AssetClass assetClass, bool officialFiiNotice, int currentQuantity)
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, assetClass, currentQuantity);
        var month = CurrentMonthDate(1).AddMonths(-1);
        var baseDate = month.AddDays(9);
        var payment = month.AddDays(24);
        if (officialFiiNotice)
            AddAnalyzedFiiNotice(db, asset, 1m, payment, baseDate, LocalNoon(baseDate));
        else
        {
            var description = assetClass == AssetClass.Fii ? "Rendimentos de R$ 1,00 por cota" : "Dividendos de R$ 1,00 por ação";
            AddDistribution(db, asset, $"{description}. Data-base: {baseDate:dd/MM/yyyy}. Pagamento em {payment:dd/MM/yyyy}.", LocalNoon(baseDate));
        }
        await db.SaveChangesAsync(ct);

        var service = new DividendForecastService(db);
        var result = await service.GetAsync(portfolio.Id, ct, month);
        var expectedEstimate = assetClass == AssetClass.BrazilianStock && currentQuantity > 0 ? (decimal?)currentQuantity : null;
        Assert.Equal(expectedEstimate ?? 0m, result!.EstimatedMonthlyAmount);
        var announcement = Assert.Single(result.Items);
        Assert.Equal(expectedEstimate, announcement.EstimatedMonthlyAmount);
        Assert.Equal(payment, announcement.PaymentDate);

        AddIncome(db, portfolio.Id, asset.Id, 35m, LocalNoon(payment));
        await db.SaveChangesAsync(ct);
        var withIncome = await service.GetAsync(portfolio.Id, ct, month);
        Assert.Equal(35m, withIncome!.EstimatedMonthlyAmount);
        var registered = Assert.Single(withIncome.Items, x => x.Source == "Rendimento registrado");
        Assert.Equal(35m, registered.EstimatedMonthlyAmount);
        Assert.Equal(payment, registered.PaymentDate);
        if (assetClass == AssetClass.BrazilianStock)
        {
            var stockAnnouncement = Assert.Single(withIncome.Items, x => x.Components is not null);
            Assert.Equal(payment, stockAnnouncement.PaymentDate);
            Assert.Null(stockAnnouncement.EstimatedMonthlyAmount);
            Assert.Equal("Dividendos", Assert.Single(stockAnnouncement.Components!).Type);
        }
        else
            Assert.Single(withIncome.Items);
    }

    [Theory]
    [InlineData(AssetClass.Fii, true)]
    [InlineData(AssetClass.Fii, false)]
    [InlineData(AssetClass.BrazilianStock, false)]
    public async Task Payment_uses_quantity_at_the_end_of_the_base_date_in_sao_paulo(AssetClass assetClass, bool officialFiiNotice)
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, assetClass, 200);
        var month = CurrentMonthDate(1).AddMonths(-1);
        var baseDate = month.AddDays(9);
        var paymentDate = month.AddDays(24);
        db.PortfolioPositionQuantities.AddRange(
            new(portfolio.Id, asset.Id, LocalNoon(baseDate.AddDays(-1)), 5),
            new(portfolio.Id, asset.Id, new DateTimeOffset(baseDate.ToDateTime(new TimeOnly(23, 30)), TimeSpan.FromHours(-3)), 10),
            new(portfolio.Id, asset.Id, LocalNoon(baseDate.AddDays(1)), 200));
        if (officialFiiNotice)
            AddAnalyzedFiiNotice(db, asset, 1m, paymentDate, baseDate, LocalNoon(baseDate));
        else
        {
            var description = assetClass == AssetClass.Fii ? "Rendimentos de R$ 1,00 por cota" : "Dividendos de R$ 1,00 por ação";
            AddDistribution(db, asset, $"{description}. Data-base: {baseDate:dd/MM/yyyy}. Pagamento em {paymentDate:dd/MM/yyyy}.", LocalNoon(baseDate));
        }
        await db.SaveChangesAsync(ct);

        var result = await new DividendForecastService(db).GetAsync(portfolio.Id, ct, month);

        Assert.Equal(10m, result!.EstimatedMonthlyAmount);
        Assert.Equal(paymentDate, Assert.Single(result.Items).PaymentDate);
    }

    [Fact]
    public async Task Fii_payments_use_the_last_known_quantity_across_months_without_backfilling_earlier_dates()
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 200, "XPLG11");
        db.PortfolioPositionQuantities.AddRange(
            new(portfolio.Id, asset.Id, LocalNoon(new(2026, 11, 26)), 193),
            new(portfolio.Id, asset.Id, LocalNoon(new(2026, 12, 5)), 200));
        AddAnalyzedFiiNotice(db, asset, 0.82m, new(2026, 11, 16), new(2026, 10, 30), LocalNoon(new(2026, 10, 30)));
        AddAnalyzedFiiNotice(db, asset, 0.82m, new(2026, 12, 14), new(2026, 11, 30), LocalNoon(new(2026, 11, 30)));
        await db.SaveChangesAsync(ct);

        var service = new DividendForecastService(db);
        var november = await service.GetAsync(portfolio.Id, ct, new(2026, 11, 1));
        var december = await service.GetAsync(portfolio.Id, ct, new(2026, 12, 1));
        var earlier = Assert.Single(november!.Items);
        Assert.Equal(new DateOnly(2026, 11, 16), earlier.PaymentDate);
        Assert.Null(earlier.EstimatedMonthlyAmount);
        Assert.Equal(158.26m, december!.EstimatedMonthlyAmount);
    }

    [Fact]
    public async Task Position_history_is_saved_only_when_the_quantity_changes()
    {
        await using var db = CreateDb();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, asset) = await Seed(db, AssetClass.Fii, 10);
        var position = db.PortfolioPositions.Single();
        position.Update(10, 10, 11);
        await db.SaveChangesAsync(ct);
        position.Update(200, 10, 11);
        await db.SaveChangesAsync(ct);

        var quantities = await db.PortfolioPositionQuantities.Where(x => x.PortfolioId == portfolio.Id && x.AssetId == asset.Id)
            .OrderBy(x => x.RecordedAt).Select(x => x.Quantity).ToListAsync(ct);

        Assert.Equal([10m, 200m], quantities);
    }

    private static DateOnly CurrentMonthDate(int day)
    {
        var localNow = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "America/Sao_Paulo");
        return new DateOnly(localNow.Year, localNow.Month, day);
    }

    private static DateTimeOffset LocalNoon(DateOnly day)
        => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(-3));

    private static PrumoDbContext CreateDb() => new(new DbContextOptionsBuilder<PrumoDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(Portfolio, Asset)> Seed(PrumoDbContext db, AssetClass assetClass, decimal quantity, string ticker = "TEST11")
    {
        var portfolio = new Portfolio("Principal");
        var asset = new Asset(ticker, "Teste", assetClass == AssetClass.Fii ? AssetType.Fii : AssetType.Stock, null, assetClass);
        db.Portfolios.Add(portfolio);
        db.Assets.Add(asset);
        db.PortfolioPositions.Add(new PortfolioPosition(portfolio.Id, asset.Id, quantity, 10, 10));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (portfolio, asset);
    }

    private static void AddIncome(PrumoDbContext db, Guid portfolioId, Guid assetId, decimal amount, DateTimeOffset date)
        => db.PortfolioCashFlows.Add(new PortfolioCashFlow(portfolioId, PortfolioCashFlowType.Income, amount, date, FinancialSource.Manual, assetId));

    private static void AddDownloadedDocument(PrumoDbContext db, Asset asset, DocumentType type, DateTimeOffset publishedAt, string category, string? sourceType = null)
    {
        var document = new Document(asset.Id, type, publishedAt, "CVM/FNET", null, "https://source/distribution", Guid.NewGuid().ToString(),
            sourceCategory: category, sourceType: sourceType);
        document.MarkDownloaded("memory://distribution", "distribution-hash");
        db.Documents.Add(document);
    }

    private static void AddAnalyzedFiiNotice(PrumoDbContext db, Asset asset, decimal amount, DateOnly payment, DateOnly baseDate, DateTimeOffset publishedAt)
    {
        var id = Guid.NewGuid().ToString();
        var document = new Document(asset.Id, DocumentType.Other, publishedAt, "FNET", id,
            $"https://fnet.bmfbovespa.com.br/fnet/publico/exibirDocumento?id={id}&cvm=true", Guid.NewGuid().ToString(),
            sourceCategory: "Aviso aos Cotistas - Estruturado", sourceType: "Rendimentos e Amortizações");
        var summary = $"Rendimentos no valor de R$ {amount:0.00} por cota, com data-base em {baseDate:dd/MM/yyyy} e pagamento em {payment:dd/MM/yyyy}.";
        db.Documents.Add(document);
        db.DocumentAnalyses.Add(new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test-v1", AnalysisImportance.Informative,
            AnalysisClassification.Distribution, false, SuggestedAction.NoAction, summary, "Impacto", "Impacto", new[] { asset.Ticker }, 1, "{}"));
    }

    private static void AddDistribution(PrumoDbContext db, Asset asset, string summary, DateTimeOffset publishedAt, string? stockCategory = "Aviso aos Acionistas")
    {
        var document = new Document(asset.Id, DocumentType.RelevantFact, publishedAt, "CVM", Guid.NewGuid().ToString(), "https://source/distribution", Guid.NewGuid().ToString(),
            sourceCategory: asset.AssetClass == AssetClass.BrazilianStock ? stockCategory : null);
        var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test-v1", AnalysisImportance.Informative, AnalysisClassification.Distribution, false, SuggestedAction.NoAction, summary, "Impacto", "Impacto", new[] { asset.Ticker }, 1, "{}");
        var item = new InvestmentEvent(analysis.Id, InvestmentEventType.Distribution, publishedAt, summary, new[] { summary });
        item.AffectedAssets.Add(asset);
        db.Documents.Add(document);
        db.DocumentAnalyses.Add(analysis);
        db.InvestmentEvents.Add(item);
    }

    private sealed class MemoryStorage(string content) : IFileStorage
    {
        private int readCount;
        public int ReadCount => readCount;

        public Task<StoredFile> SaveAsync(Guid documentId, Stream data, string extension, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref readCount);
            return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)));
        }
    }

    private sealed class FailedExtractor : IPdfTextExtractor
    {
        public Task<PdfTextExtractionResult> ExtractAsync(Stream pdf, CancellationToken cancellationToken = default)
            => Task.FromResult(new PdfTextExtractionResult(false, "", "Falha temporária"));
    }

    private sealed class TextExtractor : IPdfTextExtractor
    {
        public async Task<PdfTextExtractionResult> ExtractAsync(Stream pdf, CancellationToken cancellationToken = default)
        {
            using var reader = new StreamReader(pdf);
            return new PdfTextExtractionResult(true, await reader.ReadToEndAsync(cancellationToken), null);
        }
    }
}
