using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prumo.Api.Controllers;
using Prumo.Api.Models;
using Prumo.Application.Intelligence;
using Prumo.Application.Portfolio;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Domain.Tests;

public sealed class RadarControllerBulkTests
{
    [Fact]
    public async Task Related_stock_documents_share_radar_dashboard_sources_and_actions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("EGIE3", "Engie", AssetType.Stock, "Energia");
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        var first = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Active,
            "Convocação de assembleia para incorporação da ENGIE Brasil Energia Comercializadora Ltda.");
        var second = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Monitor, AssessmentStatus.Active,
            "Laudo de avaliação contábil para incorporação da ENGIE Brasil Energia Comercializadora Ltda.");
        var unrelated = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Active,
            "Divulgação de nova política de remuneração dos administradores.");
        var otherPortfolio = new Portfolio("Outra carteira");
        db.Add(otherPortfolio);
        var outside = AddDocumentAssessment(db, otherPortfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed,
            "Convocação de assembleia para incorporação da ENGIE Brasil Energia Comercializadora Ltda.");
        await db.SaveChangesAsync(ct);
        var controller = new RadarController(db);

        var response = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, ct: ct)).Result).Value);
        Assert.Equal(2, response.TotalItems);
        var card = Assert.Single(response.AttentionNow, x => x.Events!.Count == 2);
        Assert.Equal(2, card.Evidence.Select(x => x.DocumentId).Distinct().Count());
        var dashboard = Assert.IsType<DashboardResponse>(Assert.IsType<OkObjectResult>(
            (await new PortfoliosController(db).GetDashboard(portfolio.Id, cancellationToken: ct)).Result).Value);
        Assert.Equal(2, dashboard.AttentionNow!.Count);
        Assert.Single(dashboard.AttentionNow, x => x.Events!.Count == 2);

        await controller.DismissNotification(card.AssessmentId, portfolio.Id, ct);
        Assert.Equal(AssessmentUserState.Seen, first.UserState);
        Assert.Equal(AssessmentUserState.Seen, second.UserState);
        var notifications = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, notificationPending: true, ct: ct)).Result).Value);
        Assert.Single(notifications.AttentionNow);
        await controller.SetStatus(card.AssessmentId, portfolio.Id, new("Closed"), ct);
        Assert.Equal(AssessmentStatus.Closed, first.Status);
        Assert.Equal(AssessmentStatus.Closed, second.Status);
        Assert.Equal(AssessmentStatus.Active, unrelated.Status);
        Assert.Equal(AssessmentUserState.Unread, unrelated.UserState);
        Assert.Equal(AssessmentUserState.Unread, outside.UserState);
        await controller.SetStatus(card.AssessmentId, portfolio.Id, new("Active"), ct);
        Assert.Equal(AssessmentStatus.Active, first.Status);
        Assert.Equal(AssessmentStatus.Active, second.Status);
        Assert.Equal(AssessmentStatus.Closed, outside.Status);
        await controller.ResolveAll(portfolio.Id, ct);
        Assert.Equal(AssessmentStatus.Closed, first.Status);
        Assert.Equal(AssessmentStatus.Closed, second.Status);
        var resolved = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, ct: ct)).Result).Value);
        Assert.Equal(2, resolved.RecentUpdates.Count);
    }

    [Fact]
    public async Task Repeated_fii_meeting_in_two_report_versions_shares_one_radar_card()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("BTLG11", "BTG Pactual Logística", AssetType.Fii, null);
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        const string firstSummary = "Convocação de Assembleia Geral Extraordinária (Carta Consulta) para deliberar sobre a modernização do regulamento e nova aquisição de ativos, com votação até 28/12/2026.";
        var first = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed, firstSummary);
        var second = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed,
            "Convocação de Assembleia Geral Extraordinária para deliberar sobre a modernização do regulamento e a aprovação de nova aquisição de ativos, com prazo de votação até 28/12/2026.");
        var differentDeadline = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed,
            firstSummary.Replace("28/12/2026", "29/12/2026"));
        var differentAgenda = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed,
            firstSummary.Replace("aquisição de ativos", "venda de ativos"));
        await db.SaveChangesAsync(ct);
        var controller = new RadarController(db);

        var response = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, ct: ct)).Result).Value);
        Assert.Equal(3, response.TotalItems);
        var card = Assert.Single(response.RecentUpdates, item => item.Evidence.Select(x => x.DocumentId).Distinct().Count() == 2);
        Assert.Equal(2, card.Events!.Count);

        await controller.SetStatus(card.AssessmentId, portfolio.Id, new("Active"), ct);
        Assert.Equal(AssessmentStatus.Active, first.Status);
        Assert.Equal(AssessmentStatus.Active, second.Status);
        Assert.Equal(AssessmentStatus.Closed, differentDeadline.Status);
        Assert.Equal(AssessmentStatus.Closed, differentAgenda.Status);
        var active = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, true, notificationPending: true, ct: ct)).Result).Value);
        Assert.Single(active.AttentionNow);
        var dashboard = Assert.IsType<DashboardResponse>(Assert.IsType<OkObjectResult>(
            (await new PortfoliosController(db).GetDashboard(portfolio.Id, cancellationToken: ct)).Result).Value);
        Assert.Single(dashboard.AttentionNow!);
    }

    [Fact]
    public async Task Fii_incorporation_disclosures_share_one_radar_card_and_one_news_row()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolio = new Portfolio("Carteira de FIIs");
        var lvbi = new Asset("LVBI11", "VBI Logística", AssetType.Fii, null);
        var hglg = new Asset("HGLG11", "Pátria Logística", AssetType.Fii, null);
        foreach (var fund in new[] { lvbi, hglg })
            portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, fund.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, lvbi, hglg);
        AddDocumentAssessment(db, portfolio, lvbi, ActionRequirement.Review, AssessmentStatus.Active,
            "Incorporação do LVBI11 pelo HGLG com efetivação em 14/12/2026 e conversão de cotas em 17/12/2026.",
            publishedAt: DateTimeOffset.UtcNow.AddDays(-2));
        AddDocumentAssessment(db, portfolio, lvbi, ActionRequirement.Review, AssessmentStatus.Active,
            "Efetivação da incorporação do LVBI11 pelo HGLG11 ao fechamento do mercado em 14 de dezembro de 2026.");
        AddDocumentAssessment(db, portfolio, lvbi, ActionRequirement.Review, AssessmentStatus.Active,
            "Efetivação da incorporação do LVBI11 pelo HGLG11, extinção do LVBI11 e conversão de cotas na proporção de 0,73155207316 em 14 de dezembro de 2026.");
        AddDocumentAssessment(db, portfolio, hglg, ActionRequirement.Monitor, AssessmentStatus.Active,
            "Efetivação da incorporação do LVBI11 pelo HGLG11 e emissão de novas cotas.");
        AddDocumentAssessment(db, portfolio, lvbi, ActionRequirement.Review, AssessmentStatus.Active,
            "Mudança do prestador do serviço de escrituração de cotas pela Genial Investimentos.");
        await db.SaveChangesAsync(ct);

        var radar = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await new RadarController(db).Get(portfolio.Id, null, null, null, ct: ct)).Result).Value);
        Assert.Equal(2, radar.TotalItems);
        var radarGroup = Assert.Single(radar.AttentionNow, item => item.Events!.Count == 4);
        var documentIds = radarGroup.Evidence.Select(x => x.DocumentId).Distinct().Order().ToArray();
        Assert.Equal(4, documentIds.Length);

        var portfolios = new PortfoliosController(db);
        var dashboard = Assert.IsType<DashboardResponse>(Assert.IsType<OkObjectResult>(
            (await portfolios.GetDashboard(portfolio.Id, cancellationToken: ct)).Result).Value);
        Assert.Equal(2, dashboard.AttentionNow!.Count);
        Assert.Single(dashboard.AttentionNow, item => item.Events!.Count == 4);
        Assert.Equal(2, dashboard.RecentUpdatesTotalItems);
        var group = Assert.Single(dashboard.RecentUpdates!, item => item.GroupedDocuments is not null);
        Assert.Equal(documentIds.Select(id => (Guid?)id), group.GroupedDocuments!.Select(item => item.DocumentId).Order());
        var publicationDates = await db.Documents.ToDictionaryAsync(d => d.Id, d => d.PublishedAt, ct);
        Assert.All(group.GroupedDocuments!, child => Assert.Equal(publicationDates[child.DocumentId!.Value], child.OccurredAt));

        var first = Assert.IsType<PaginatedResponse<DashboardAssessment>>(Assert.IsType<OkObjectResult>(
            (await portfolios.GetNews(portfolio.Id, pageSize: 1, cancellationToken: ct)).Result).Value);
        var next = Assert.IsType<PaginatedResponse<DashboardAssessment>>(Assert.IsType<OkObjectResult>(
            (await portfolios.GetNews(portfolio.Id, pageSize: 1, cancellationToken: ct, initialOffset: 1)).Result).Value);
        Assert.Equal(2, first.TotalItems);
        Assert.Equal(1, next.TotalItems);
        Assert.Equal(dashboard.RecentUpdates!.Select(item => item.DocumentId), first.Items.Concat(next.Items).Select(item => item.DocumentId));
        var pagedGroup = Assert.Single(first.Items.Concat(next.Items), item => item.GroupedDocuments is not null);
        Assert.All(pagedGroup.GroupedDocuments!, child => Assert.Equal(publicationDates[child.DocumentId!.Value], child.OccurredAt));
    }

    [Fact]
    public async Task Structured_events_share_one_document_card_and_its_actions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("TRXF11", "TRX", AssetType.Stock, "Teste");
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        var first = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed);
        await db.SaveChangesAsync(ct);
        var firstEvent = await db.InvestmentEvents.SingleAsync(e => e.Id == first.InvestmentEventId, ct);
        firstEvent.SetRadarDetails(new(Importance: "Relevant"));
        var siblings = new[] { "Recompra de cotas", "Compra Meli City" }.Select(summary =>
        {
            var e = new InvestmentEvent(firstEvent.DocumentAnalysisId, InvestmentEventType.AssetTransaction, null, summary, []);
            e.SetRadarDetails(new(Importance: "Relevant"));
            e.AffectedAssets.Add(asset);
            var a = new PortfolioAssessment(portfolio.Id, e.Id, AttentionPriority.High, ActionRequirement.Review,
                CapitalDecisionImpact.None, AssessmentStatus.Closed, AssessmentUserState.Unread,
                summary, "Motivo", "Comportamento", IntelligenceConfidence.High, null,
                PortfolioImpactAssessmentService.CurrentVersion, PortfolioSnapshotKeyCalculator.Calculate(portfolio), e.Version);
            db.AddRange(e, a);
            return a;
        }).ToList();
        var unrelated = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed);
        var otherPortfolio = AddAssessment(db, Guid.NewGuid(), AnalysisImportance.Relevant, ActionRequirement.Review);
        await db.SaveChangesAsync(ct);
        var controller = new RadarController(db);

        var result = await controller.Get(portfolio.Id, null, null, null, ct: ct);
        var response = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(2, response.TotalItems);
        var card = Assert.Single(response.RecentUpdates, i => i.DocumentAnalysisId == firstEvent.DocumentAnalysisId);
        Assert.Equal(3, card.Events!.Count);
        Assert.Contains(card.Events, e => e.Summary == "Recompra de cotas");
        Assert.Contains(card.Events, e => e.Summary == "Compra Meli City");

        await controller.SetStatus(card.AssessmentId, portfolio.Id, new("Active"), ct);
        Assert.All(siblings.Append(first), a => Assert.Equal(AssessmentStatus.Active, a.Status));
        await controller.DismissNotification(card.AssessmentId, portfolio.Id, ct);
        Assert.All(siblings.Append(first), a => Assert.Equal(AssessmentUserState.Seen, a.UserState));
        await controller.SetStatus(card.AssessmentId, portfolio.Id, new("Closed"), ct);
        Assert.All(siblings.Append(first), a => Assert.Equal(AssessmentStatus.Closed, a.Status));
        Assert.Equal(AssessmentUserState.Unread, unrelated.UserState);
        Assert.Equal(AssessmentStatus.Detected, otherPortfolio.Status);
        Assert.Equal(AssessmentUserState.Unread, otherPortfolio.UserState);
    }

    [Fact]
    public async Task Resolve_all_keeps_monitoring_informative_events_and_other_portfolios_unchanged()
    {
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolioId = Guid.NewGuid();
        var attention = AddAssessment(db, portfolioId, AnalysisImportance.Relevant, ActionRequirement.Review);
        var repeat = AddAssessment(db, portfolioId, AnalysisImportance.Informative, ActionRequirement.Monitor,
            new(Importance: "Relevant", Novelty: "Repeat"));
        var routine = AddAssessment(db, portfolioId, AnalysisImportance.Relevant, ActionRequirement.None,
            new(Importance: "Informative"));
        var otherPortfolio = AddAssessment(db, Guid.NewGuid(), AnalysisImportance.Informative, ActionRequirement.Monitor,
            new(Importance: "Relevant", Novelty: "Repeat"));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new RadarController(db).ResolveAll(portfolioId, TestContext.Current.CancellationToken);

        Assert.Equal(1, Assert.IsType<RadarBulkUpdateResponse>(Assert.IsType<OkObjectResult>(result.Result).Value).UpdatedCount);
        Assert.Equal(AssessmentStatus.Closed, attention.Status);
        Assert.Equal(AssessmentStatus.Detected, repeat.Status);
        Assert.Equal(AssessmentStatus.Detected, routine.Status);
        Assert.Equal(AssessmentStatus.Detected, otherPortfolio.Status);
    }

    [Fact]
    public async Task Resolve_all_closes_action_only_radar_item_but_not_informative_document()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new PrumoDbContext(options);
        var portfolioId = Guid.NewGuid();
        var actionItem = AddAssessment(db, portfolioId, AnalysisImportance.Relevant, ActionRequirement.Review);
        var informativeItem = AddAssessment(db, portfolioId, AnalysisImportance.Informative, ActionRequirement.None);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new RadarController(db).ResolveAll(portfolioId, CancellationToken.None);

        Assert.Equal(1, Assert.IsType<RadarBulkUpdateResponse>(Assert.IsType<OkObjectResult>(result.Result).Value).UpdatedCount);
        Assert.Equal(AssessmentStatus.Closed, actionItem.Status);
        Assert.Equal(AssessmentStatus.Detected, informativeItem.Status);
    }

    [Fact]
    public async Task Reading_a_notification_does_not_close_its_radar_situation()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new PrumoDbContext(options);
        var portfolioId = Guid.NewGuid();
        var assessment = AddAssessment(db, portfolioId, AnalysisImportance.Relevant, ActionRequirement.Review);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new RadarController(db).DismissNotification(assessment.Id, portfolioId, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(AssessmentUserState.Seen, assessment.UserState);
        Assert.Equal(AssessmentStatus.Detected, assessment.Status);
    }

    [Fact]
    public async Task Radar_lists_only_attention_and_resolved_documents()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new PrumoDbContext(options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("TEST", "Ativo teste", AssetType.Stock, "Teste");
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        var attention = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Active);
        var resolved = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Review, AssessmentStatus.Closed);
        var monitoring = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.Monitor, AssessmentStatus.Active);
        var other = AddDocumentAssessment(db, portfolio, asset, ActionRequirement.None, AssessmentStatus.Active);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new RadarController(db).Get(portfolio.Id, null, null, null, ct: TestContext.Current.CancellationToken);
        var response = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var listed = response.AttentionNow.Concat(response.RecentUpdates).Select(item => item.AssessmentId).ToList();

        Assert.All(response.AttentionNow.Concat(response.RecentUpdates), item => Assert.Equal("Impacto do documento", item.Impact));
        Assert.Equal(2, response.TotalItems);
        Assert.Contains(attention.Id, listed);
        Assert.Contains(resolved.Id, listed);
        Assert.DoesNotContain(other.Id, listed);
        Assert.DoesNotContain(monitoring.Id, listed);
        Assert.Single(response.AttentionNow);
        Assert.Single(response.RecentUpdates);
        Assert.Equal(1, response.RequiresAttention);
    }

    [Fact]
    public async Task Radar_places_older_open_cards_before_newer_closed_cards_across_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("TEST", "Ativo teste", AssetType.Stock, "Teste");
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        var now = DateTimeOffset.UtcNow;
        var open = Enumerable.Range(11, 2).Select(days => AddDocumentAssessment(db, portfolio, asset,
            ActionRequirement.Review, AssessmentStatus.Active, publishedAt: now.AddDays(-days))).ToList();
        var closed = Enumerable.Range(1, 10).Select(days => AddDocumentAssessment(db, portfolio, asset,
            ActionRequirement.Review, AssessmentStatus.Closed, publishedAt: now.AddDays(-days))).ToList();
        await db.SaveChangesAsync(ct);
        var controller = new RadarController(db);

        var first = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, page: 1, pageSize: 10, ct: ct)).Result).Value);
        var second = Assert.IsType<RadarResponse>(Assert.IsType<OkObjectResult>(
            (await controller.Get(portfolio.Id, null, null, null, page: 2, pageSize: 10, ct: ct)).Result).Value);

        Assert.Equal(open.Select(x => x.Id), first.AttentionNow.Select(x => x.AssessmentId));
        Assert.Equal(closed.Take(8).Select(x => x.Id), first.RecentUpdates.Select(x => x.AssessmentId));
        Assert.Empty(second.AttentionNow);
        Assert.Equal(closed.Skip(8).Select(x => x.Id), second.RecentUpdates.Select(x => x.AssessmentId));
    }

    private static PortfolioAssessment AddDocumentAssessment(PrumoDbContext db, Portfolio portfolio, Asset asset, ActionRequirement action, AssessmentStatus status, string summary = "Evento", DateTimeOffset? publishedAt = null)
    {
        var document = new Document(asset.Id, (DocumentType)0, publishedAt ?? DateTimeOffset.UtcNow, "Teste", null, "https://example.com/document", Guid.NewGuid().ToString());
        var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test-v1", AnalysisImportance.Relevant,
            AnalysisClassification.Other, action != ActionRequirement.None, SuggestedAction.Monitor,
            "Resumo", "Impacto do documento", "Impacto da carteira", [asset.Ticker], 1, "{}");
        var investmentEvent = new InvestmentEvent(analysis.Id, InvestmentEventType.CorporateAction, DateTimeOffset.UtcNow, summary, []);
        investmentEvent.AffectedAssets.Add(asset);
        investmentEvent.Evidence.Add(new InvestmentEventEvidence(investmentEvent.Id, analysis.Id, document.Id, summary));
        var assessment = new PortfolioAssessment(portfolio.Id, investmentEvent.Id, AttentionPriority.High, action,
            CapitalDecisionImpact.None, status, AssessmentUserState.Unread,
            "Resumo", "Motivo", "Comportamento", IntelligenceConfidence.High, null,
            PortfolioImpactAssessmentService.CurrentVersion, PortfolioSnapshotKeyCalculator.Calculate(portfolio), investmentEvent.Version);
        db.AddRange(document, analysis, investmentEvent, assessment);
        return assessment;
    }

    private static PortfolioAssessment AddAssessment(PrumoDbContext db, Guid portfolioId, AnalysisImportance importance, ActionRequirement action, RadarEventDetails? details = null)
    {
        var document = new Document(Guid.NewGuid(), DocumentType.Other, DateTimeOffset.UtcNow,
            "Teste", null, "https://example.test/document", Guid.NewGuid().ToString());
        var analysis = new DocumentAnalysis(Guid.NewGuid(), document.Id, "test", "test-v1", importance,
            AnalysisClassification.Other, action != ActionRequirement.None, SuggestedAction.Monitor,
            "Resumo", "Impacto", "Impacto", ["TEST"], 1, "{}");
        var investmentEvent = new InvestmentEvent(analysis.Id, InvestmentEventType.AssetTransaction,
            DateTimeOffset.UtcNow, "Evento", []);
        if (details is not null) investmentEvent.SetRadarDetails(details);
        var assessment = new PortfolioAssessment(portfolioId, investmentEvent.Id, AttentionPriority.High, action,
            CapitalDecisionImpact.None, AssessmentStatus.Detected, AssessmentUserState.Unread,
            "Resumo", "Motivo", "Comportamento", IntelligenceConfidence.High, null);
        db.AddRange(document, analysis, investmentEvent, assessment);
        return assessment;
    }
}
