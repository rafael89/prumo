using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Prumo.Application.Intelligence;
using Prumo.Application.Portfolio;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Prumo.Worker;

namespace Prumo.Domain.Tests;

public sealed class HistoricalMaterialityReconciliationTests
{
    [Fact]
    public async Task Trading_notice_repair_requires_source_confirmation_and_does_not_duplicate_alerts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb(Guid.NewGuid().ToString("N"));
        var asset = new Asset("TRXF11", "Fundo", AssetType.Fii, null);
        var portfolio = new Portfolio("Carteira");
        var position = new PortfolioPosition(portfolio.Id, asset.Id, 10, 100, 100);
        position.SetPortfolioWeight(1000);
        var document = new Document(asset.Id, DocumentType.RelevantFact, DateTimeOffset.UtcNow, "FNet",
            "doc", "https://example.test/notice", "notice");
        document.MarkProcessed();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        var summary = $"Em {date:dd/MM/yyyy} haverá o rebalanceamento do índice FTSE. Isso pode gerar oscilações atípicas no preço.";
        var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test", AnalysisImportance.Informative,
            AnalysisClassification.Operational, false, SuggestedAction.NoAction, summary, "Impacto", "Carteira", [asset.Ticker], 1, "{}");
        db.AddRange(portfolio, asset, position, document, analysis);
        await db.SaveChangesAsync(ct);
        var service = Service(db);
        await service.ReconcileTradingAlertsAsync((_, _) => Task.FromResult<string?>(null), ct);
        Assert.Empty(db.InvestmentEvents);
        await service.ReconcileTradingAlertsAsync((_, _) => Task.FromResult<string?>(summary), ct);
        await service.ReconcileTradingAlertsAsync((_, _) => throw new InvalidOperationException("Already repaired"), ct);
        db.ChangeTracker.Clear();
        Assert.Equal(AnalysisImportance.Relevant, (await db.DocumentAnalyses.SingleAsync(ct)).Importance);
        Assert.Equal(date, (await db.InvestmentEvents.SingleAsync(ct)).RadarDetails?.TradingAlertThrough);
        Assert.Equal(ActionRequirement.Monitor, (await db.PortfolioAssessments.SingleAsync(ct)).ActionRequirement);
    }

    [Fact]
    public async Task Reconciliation_persists_historical_reclassification_and_is_idempotent()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        await using (var seed = CreateDb(databaseName))
        {
            var asset = new Asset("TEST11", "Ativo teste", AssetType.Fii, "Teste");
            var portfolio = new Portfolio("Carteira teste");
            portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 100m, 6m));
            var document = new Document(asset.Id, DocumentType.Other, DateTimeOffset.UtcNow.AddYears(-2), "historico", "historico-1", "https://example.test/historico", Guid.NewGuid().ToString("N"));
            document.MarkProcessed();
            var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "legacy-model", "legacy-prompt-v1", AnalysisImportance.Relevant, AnalysisClassification.Distribution, false, SuggestedAction.NoAction, "Distribuição recorrente", "Pagamento regular dentro do padrão", "Impacto", new[] { asset.Ticker }, 1m, "{}");
            var investmentEvent = new InvestmentEvent(analysis.Id, InvestmentEventType.Distribution, document.PublishedAt, "Distribuição recorrente", Array.Empty<string>());
            investmentEvent.AffectedAssets.Add(asset);
            seed.AddRange(asset, portfolio, document, analysis, investmentEvent);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);

            var snapshot = PortfolioSnapshotKeyCalculator.Calculate(portfolio);
            var assessment = new PortfolioAssessment(portfolio.Id, investmentEvent.Id, AttentionPriority.High, ActionRequirement.Review, CapitalDecisionImpact.Caution, AssessmentStatus.Detected, AssessmentUserState.Unread, "avaliação antiga", "motivo antigo", "ação antiga", IntelligenceConfidence.High, null, PortfolioImpactAssessmentService.CurrentVersion, snapshot, investmentEvent.Version);
            assessment.AttachInvestmentEvent(investmentEvent);
            seed.PortfolioAssessments.Add(assessment);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, await seed.Documents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(DocumentProcessingStatus.Processed, (await seed.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ProcessingStatus);
        }

        HistoricalMaterialityReconciliationReport firstReport;
        await using (var run = CreateDb(databaseName))
        {
            Assert.Equal(1, await run.Documents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(DocumentProcessingStatus.Processed, (await run.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ProcessingStatus);
            Assert.Equal(1, await run.Documents.Where(x => x.ProcessingStatus == DocumentProcessingStatus.Processed).CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal((await run.Documents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Id, (await run.DocumentAnalyses.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DocumentId);
            firstReport = await Service(run).ReconcileAsync(CancellationToken.None);
        }

        Assert.Equal(1, firstReport.Inspected);
        Assert.Equal(1, firstReport.Eligible);
        Assert.Equal(1, firstReport.Changed);

        await using (var verify = CreateDb(databaseName))
        {
            var persisted = await verify.DocumentAnalyses.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(AnalysisImportance.Informative, persisted.Importance);
            Assert.Equal(1, await verify.DocumentAnalyses.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(1, await verify.InvestmentEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            var assessment = await verify.PortfolioAssessments.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ActionRequirement.None, assessment.ActionRequirement);
            Assert.Equal(CapitalDecisionImpact.None, assessment.CapitalDecisionImpact);
            Assert.Equal(AttentionPriority.Low, assessment.AttentionPriority);
        }

        Assert.Equal(1, firstReport.Inspected);
        Assert.Equal(1, firstReport.Eligible);
        Assert.Equal(1, firstReport.Changed);
        Assert.Equal(1, firstReport.RelevantToInformative);

        await using (var secondRun = CreateDb(databaseName))
        {
            var secondReport = await Service(secondRun).ReconcileAsync(CancellationToken.None);
            Assert.Equal(0, secondReport.Changed);
            Assert.Equal(0, secondReport.RelevantToInformative);
        }
    }

    private static HistoricalMaterialityReconciliationService Service(PrumoDbContext db)
        => new(db, new PortfolioImpactAssessmentService(), NullLogger<HistoricalMaterialityReconciliationService>.Instance);

    private static PrumoDbContext CreateDb(string name)
        => new(new DbContextOptionsBuilder<PrumoDbContext>().UseInMemoryDatabase(name).Options);
}
