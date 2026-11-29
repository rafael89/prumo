using Prumo.Application.Intelligence;
using Prumo.Application.Portfolio;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Prumo.Api.Controllers;
using Prumo.Api.Models;

namespace Prumo.Domain.Tests;

public sealed class DashboardRegressionTests
{
    [Fact]
    public async Task Dashboard_ignores_assessment_when_analysis_document_is_missing()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new PrumoDbContext(options);
        var portfolio = new Portfolio("Carteira sem documento");
        var investmentEvent = new InvestmentEvent(Guid.NewGuid(), InvestmentEventType.Other, DateTimeOffset.UtcNow, "Evento legado", Array.Empty<string>());
        db.AddRange(portfolio, investmentEvent, CreateAssessment(portfolio.Id, investmentEvent, "portfolio-impact-v1"));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new Prumo.Api.Controllers.PortfoliosController(db).GetDashboard(portfolio.Id, cancellationToken: TestContext.Current.CancellationToken);

        var response = Assert.IsType<OkObjectResult>(result.Result);
        Assert.IsType<DashboardResponse>(response.Value);
    }

    [Fact]
    public async Task Current_assessments_deduplicate_one_event()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new PrumoDbContext(options);
        var portfolio = new Portfolio("Carteira teste");
        var asset = new Asset("TEST", "Ativo teste", AssetType.Stock, "Teste");
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        var investmentEvent = new InvestmentEvent(Guid.NewGuid(), InvestmentEventType.Other, DateTimeOffset.UtcNow, "Notícia repetida", Array.Empty<string>());
        investmentEvent.AffectedAssets.Add(asset);
        db.AddRange(portfolio, asset, investmentEvent);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.AddRange(
            CreateAssessment(portfolio.Id, investmentEvent, "portfolio-impact-v1"),
            CreateAssessment(portfolio.Id, investmentEvent, "portfolio-impact-v1"));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var loaded = await db.PortfolioAssessments.AsNoTracking().Include(x => x.InvestmentEvent!).ThenInclude(x => x.AffectedAssets).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var current = await new Prumo.Api.Services.PortfolioAssessmentCurrentService(db, new PortfolioImpactAssessmentService(), new PortfolioAssessmentFreshnessEvaluator(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Prumo.Api.Services.PortfolioAssessmentCurrentService>.Instance)
            .EnsureFreshAsync(portfolio, Array.Empty<TargetAllocation>(), loaded, CancellationToken.None);

        Assert.Single(current);
        Assert.Equal(PortfolioImpactAssessmentService.CurrentVersion, current[0].AssessmentVersion);
    }

    [Fact]
    public async Task News_counts_repeated_elections_once_and_keeps_other_decisions_and_filings_readable()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new PrumoDbContext(options);
        var portfolio = new Portfolio("Carteira de notícias");
        var asset = new Asset("TAEE11", "TAESA", AssetType.Stock, null);
        portfolio.Positions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 10m, 10m, 10m));
        db.AddRange(portfolio, asset);
        var electionDate = new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
        const string person = "Marco Aurélio Martins da Costa Vasconcelos";
        var election = $"Eleição do Sr. {person} como Presidente do Conselho de Administração.";
        Document AddPublication(string summary, DateTimeOffset publishedAt, DateTimeOffset? occurredAt,
            string? eventSummary = null, bool hasOtherDecision = false, string? textHash = null)
        {
            var id = Guid.NewGuid().ToString();
            var document = new Document(asset.Id, DocumentType.Other, publishedAt, "CVM/FNET", id, $"https://example.test/{id}", id);
            if (textHash is not null) document.SetTextHash(textHash);
            var job = new ProcessingJob(document.Id, ProcessingJobType.AnalyzeDocument, publishedAt);
            var analysis = new DocumentAnalysis(job.Id, document.Id, "test", "test", AnalysisImportance.Informative,
                AnalysisClassification.Governance, false, SuggestedAction.NoAction, summary, "Impacto", "Carteira", [asset.Ticker], 1m, "{}");
            var investmentEvent = new InvestmentEvent(analysis.Id, InvestmentEventType.Governance, occurredAt, eventSummary ?? summary, []);
            investmentEvent.AffectedAssets.Add(asset);
            db.AddRange(document, job, analysis, investmentEvent);
            if (eventSummary is not null) db.Add(CreateAssessment(portfolio.Id, investmentEvent, PortfolioImpactAssessmentService.CurrentVersion));
            if (hasOtherDecision)
                db.Add(new InvestmentEvent(analysis.Id, InvestmentEventType.AssetTransaction, occurredAt, "Aprovação de aquisição de um ativo.", []));
            return document;
        }

        AddPublication($"A Transmissora Aliança de Energia Elétrica S.A. realizou Reunião Extraordinária do Conselho de Administração em 26 de novembro de 2026, na qual os conselheiros elegeram por unanimidade, com abstenção do próprio eleito por conflito de interesse, o Sr. {person} para exercer o cargo de Presidente do Conselho de Administração para o restante do mandato unificado em curso, com vigência até a Assembleia Geral Ordinária de 2027.",
            electionDate.AddDays(-1), electionDate.AddDays(-1), eventSummary: "Eleição do Sr.");
        AddPublication($"A Transmissora Aliança de Energia Elétrica S.A. (TAESA) informou que o Conselho de Administração elegeu o Sr. {person} para o cargo de Presidente do Conselho de Administração da Companhia, em reunião realizada em 26 de novembro de 2026.",
            electionDate.AddDays(-1).AddHours(1), null, eventSummary: "Eleição do Sr.");
        var latest = AddPublication($"A Transmissora Aliança de Energia Elétrica S.A. (TAEE11) divulgou a ata da Reunião Extraordinária do Conselho de Administração realizada em 26 de novembro de 2026, na qual os conselheiros aprovaram por unanimidade a eleição do Sr. {person} para o cargo de Presidente do Conselho de Administração, com vigência até a Assembleia Geral Ordinária de 2027.",
            electionDate.AddDays(1), electionDate, eventSummary: "Eleição do Sr.");
        var differentElection = AddPublication(election, electionDate.AddDays(-1), electionDate.AddDays(-1));
        var updatedMandate = AddPublication(election + " O mandato segue até a assembleia de 2028.", electionDate.AddHours(3), electionDate);
        var broaderMinutes = AddPublication(election, electionDate.AddHours(2), electionDate, hasOtherDecision: true);
        AddPublication("Atualização administrativa.", electionDate.AddDays(-2), null, textHash: "identical-content");
        var newerCopy = AddPublication("Comunicado de atualização administrativa.", electionDate.AddDays(-1), null, textHash: "identical-content");
        var ct = TestContext.Current.CancellationToken;
        await db.SaveChangesAsync(ct);
        var controller = new PortfoliosController(db);

        async Task<PaginatedResponse<DashboardAssessment>> Page(int page) => Assert.IsType<PaginatedResponse<DashboardAssessment>>(
            Assert.IsType<OkObjectResult>((await controller.GetNews(portfolio.Id, page, 2, ct)).Result).Value);

        var first = await Page(1);
        var second = await Page(2);
        var dashboard = Assert.IsType<DashboardResponse>(Assert.IsType<OkObjectResult>((await controller.GetDashboard(portfolio.Id, cancellationToken: ct)).Result).Value);
        var pagedIds = first.Items.Concat(second.Items).Concat((await Page(3)).Items).Select(item => item.DocumentId).ToArray();
        Assert.Equal(5, first.TotalItems);
        Assert.Equal(3, first.TotalPages);
        Assert.Equal(first.TotalItems, dashboard.RecentUpdatesTotalItems);
        Assert.Equal(pagedIds, dashboard.RecentUpdates!.Select(item => item.DocumentId));
        Assert.Equal(latest.Id, pagedIds[0]);
        Assert.True(first.Items[0].HasRadarAssessment);
        Assert.Equal($"Eleição de {person} para a presidência do Conselho de Administração.", first.Items[0].EventSummary);
        Assert.Contains(differentElection.Id, pagedIds);
        Assert.Contains(updatedMandate.Id, pagedIds);
        Assert.Contains(broaderMinutes.Id, pagedIds);
        Assert.Contains(newerCopy.Id, pagedIds);
        Assert.Equal(8, await db.Documents.CountAsync(ct));
        Assert.Equal(8, await db.DocumentAnalyses.CountAsync(ct));
    }

    private static PortfolioAssessment CreateAssessment(Guid portfolioId, InvestmentEvent investmentEvent, string version)
    {
        var assessment = new PortfolioAssessment(portfolioId, investmentEvent.Id, AttentionPriority.Low, ActionRequirement.None, CapitalDecisionImpact.None, AssessmentStatus.Detected, AssessmentUserState.Unread, "Resumo", "Motivo", "Nenhuma ação necessária", IntelligenceConfidence.Medium, null, version, "snapshot-antigo", investmentEvent.Version);
        assessment.AttachInvestmentEvent(investmentEvent);
        return assessment;
    }
}
