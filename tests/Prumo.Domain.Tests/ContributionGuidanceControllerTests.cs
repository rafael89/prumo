using Prumo.Api.Controllers;
using Prumo.Api.Services;
using Prumo.Application.Abstractions;
using Prumo.Application.Contributions;
using Prumo.Application.Intelligence;
using Prumo.Application.Portfolio;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Prumo.Infrastructure.MarketData;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace Prumo.Domain.Tests;

public sealed class ContributionGuidanceControllerTests
{
    [Fact]
    public async Task GetPrioritizesMentionedAlternativesBeforeLimitingResults()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var avoided = new[] { "EGIE30", "ITSA4", "BBSE3", "VGIP11", "VRTA11", "TAEE11", "EGIE3" }
            .Select(ticker => new AvoidedCandidate(Guid.NewGuid(), ticker, AssetClass.Fii,
                ContributionAvoidanceReasonType.LowerPriority, "Outra opção.", [])).ToArray();
        var baseline = new PersistedContributionBaseline(ContributionGuidanceStatus.Calculated, portfolio.Id, 4_000m, [],
            avoided, [], 4_000m, ContributionAllocationStyle.NoAllocation, [], [], "1", [], DateTimeOffset.UtcNow);
        var guidance = AddCompletedGuidance(db, portfolio, targets, "test",
            candidatesJson: JsonSerializer.Serialize(new PersistedContributionGuidanceWorkItem(baseline, [])),
            reasoning: "Comparei egie3 e TAEE11.");
        var ct = TestContext.Current.CancellationToken;
        await db.SaveChangesAsync(ct);
        var result = await CreateController(db).Get(portfolio.Id, guidance.Id, ct);
        var response = Assert.IsType<OkObjectResult>(result.Result);
        var items = JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web).GetProperty("avoidedCandidates");
        Assert.Equal(5, items.GetArrayLength());
        Assert.Equal("EGIE3", items[0].GetProperty("ticker").GetString());
        Assert.Equal("TAEE11", items[1].GetProperty("ticker").GetString());
    }

    [Fact]
    public async Task GenerateDoesNotReuseGuidanceFromPreviousEngineVersion()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var oldGuidance = AddCompletedGuidance(db, portfolio, targets, "R4-2.0");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var guidances = await db.ContributionGuidances.OrderBy(x => x.GeneratedAt).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, guidances.Count);
        Assert.Equal(oldGuidance.Id, guidances[0].Id);
        Assert.Equal(ContributionQualityValidator.Version, guidances[1].EngineVersion);
        Assert.Equal("pending-ai", guidances[1].Provider);
        Assert.Equal(ContributionGuidanceJobStatus.Queued, await db.ContributionGuidanceJobs
            .Where(x => x.ContributionGuidanceId == guidances[1].Id)
            .Select(x => x.Status)
            .SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateCreatesNewGuidanceEvenWhenCurrentVersionIsCompleted()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var currentGuidance = AddCompletedGuidance(db, portfolio, targets, ContributionQualityValidator.Version);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var guidances = await db.ContributionGuidances.OrderBy(x => x.GeneratedAt).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, guidances.Count);
        Assert.Equal(currentGuidance.Id, guidances[0].Id);
        Assert.Equal(ContributionQualityValidator.Version, guidances[1].EngineVersion);
        Assert.Equal("pending-ai", guidances[1].Provider);
        Assert.Equal(ContributionGuidanceJobStatus.Queued, await db.ContributionGuidanceJobs
            .Where(x => x.ContributionGuidanceId == guidances[1].Id)
            .Select(x => x.Status)
            .SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateDoesNotReuseGuidanceWhenIntelligenceContextChanged()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var staleGuidance = AddCompletedGuidance(db, portfolio, targets, "R4-3.0", "stale-intelligence-context");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var guidances = await db.ContributionGuidances.OrderBy(x => x.GeneratedAt).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, guidances.Count);
        Assert.Equal(staleGuidance.Id, guidances[0].Id);
        var job = await db.ContributionGuidanceJobs.SingleAsync(x => x.ContributionGuidanceId == guidances[1].Id, TestContext.Current.CancellationToken);
        var saved = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        Assert.Equal(33.33m, Assert.Single(saved.Candidates).ComparePrice()!.DifferencePercent);
        Assert.Equal(ContributionIntelligenceContextKeyCalculator.Calculate([], saved.Candidates), guidances[1].IntelligenceContextKey);
    }

    [Fact]
    public async Task GetSeparatesR5DecisionEngineFromR4DeterministicBaseline()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var guidance = AddCompletedGuidance(db, portfolio, targets, "R4-9.2");
        guidance.UpdateIntelligence("AI", "model-x", "IntelligenceAvailable", "Aloca\u00e7\u00e3o R5.", "{\"engineVersion\":\"R5-ai-allocation\"}");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Get(portfolio.Id, guidance.Id, CancellationToken.None);

        var response = Assert.IsType<OkObjectResult>(result.Result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response.Value));
        var analysis = document.RootElement.GetProperty("analysis");
        Assert.Equal("R5-ai-allocation", analysis.GetProperty("decisionEngineVersion").GetString());
        Assert.Equal("R4-9.2", analysis.GetProperty("baselineEngineVersion").GetString());
    }

    [Fact]
    public async Task GetCorrectsLegacyAvoidedReasonForAClassWithoutBudget()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var fiiId = Guid.NewGuid();
        var blockedId = Guid.NewGuid();
        var candidates = new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(fiiId), "FIIA11", AssetClass.Fii, 100, 20, 25, 10, 0, false, []),
            new ContributionCandidate(CandidateIdentity.Known(blockedId), "FIIB11", AssetClass.Fii, 25, 5, 25, 10, 0, true, [])
        };
        var baseline = new PersistedContributionBaseline(ContributionGuidanceStatus.Calculated, portfolio.Id, 4_000m, [],
            [new(fiiId, "FIIA11", AssetClass.Fii, ContributionAvoidanceReasonType.LowerPriority, "Outro ativo da classe foi priorizado.", []),
             new(blockedId, "FIIB11", AssetClass.Fii, ContributionAvoidanceReasonType.CapitalDecisionBlock, "Ativo bloqueado.", [])],
            [], 4_000m, ContributionAllocationStyle.NoAllocation, [], [], "1", [], DateTimeOffset.UtcNow);
        var workItem = new PersistedContributionGuidanceWorkItem(baseline, candidates.Select(PersistedContributionCandidate.From).ToArray());
        var guidance = AddCompletedGuidance(db, portfolio, targets, "R4-9.2", candidatesJson: JsonSerializer.Serialize(workItem));
        var ct = TestContext.Current.CancellationToken;
        await db.SaveChangesAsync(ct);

        var result = await CreateController(db).Get(portfolio.Id, guidance.Id, ct);
        var response = Assert.IsType<OkObjectResult>(result.Result);
        var avoided = JsonSerializer.SerializeToElement(response.Value).GetProperty("avoidedCandidates");

        Assert.Equal("A classe ficou sem orçamento neste aporte.", avoided[0].GetProperty("reason").GetString());
        Assert.Equal("Ativo bloqueado.", avoided[1].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task GenerateExcludesKnownCatalogAssetWithoutCurrentPosition()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var catalogAsset = new Asset("WEGE3", "WEG", AssetType.Stock, "Industrial");
        db.Assets.Add(catalogAsset);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        db.AssetPrices.AddRange(new AssetPrice(catalogAsset.Id, today.AddDays(-1), 30m, "BRL", "test", DateTimeOffset.UtcNow),
            new AssetPrice(catalogAsset.Id, today, 32.55m, "BRL", "test", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var workItem = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson);
        Assert.NotNull(workItem);
        Assert.DoesNotContain("positions", job.CandidatesJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(workItem!.Candidates, candidate => candidate.Identity.AssetId == catalogAsset.Id || !candidate.HasPosition);
        Assert.All(workItem.Candidates, candidate => Assert.NotNull(candidate.CandidateIntelligence));
    }

    [Fact]
    public async Task GeneratePersistsCuratedStructuralMetadataBeforeCreatingCandidates()
    {
        await using var db = CreateDbContext();
        var (portfolio, _) = await SeedPortfolioAsync(db);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var petr4 = await db.Assets.SingleAsync(asset => asset.Ticker == "PETR4", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(EconomicSector.Energy, petr4.SectorCategory);
        Assert.Equal("BR", petr4.ListingCountryCode);
        Assert.Equal("BRL", petr4.TradingCurrency);
        Assert.Empty(petr4.GeographicExposures);
    }

    [Fact]
    public async Task GenerateBoundsPersistedCandidateContextWithoutChangingTheLegacyEvidenceCount()
    {
        await using var db = CreateDbContext();
        var (portfolio, _) = await SeedPortfolioAsync(db);
        var asset = await db.Assets.SingleAsync(x => x.Ticker == "PETR4", cancellationToken: TestContext.Current.CancellationToken);
        var publishedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var source = new Document(asset.Id, DocumentType.RelevantFact, publishedAt, "Teste", null, "https://example.test/doc", Guid.NewGuid().ToString());
        var analysis = new DocumentAnalysis(Guid.NewGuid(), source.Id, "test", "test-v1", AnalysisImportance.Informative,
            AnalysisClassification.Other, false, SuggestedAction.NoAction, "Resumo", "Impacto", "Impacto", [asset.Ticker], 1, "{}");
        db.AddRange(source, analysis);
        for (var index = 0; index < 40; index++)
        {
            var investmentEvent = new InvestmentEvent(analysis.Id, InvestmentEventType.Other, publishedAt.AddDays(-index), new string('E', 8_000), new[] { new string('F', 2_000) });
            investmentEvent.AffectedAssets.Add(asset);
            db.InvestmentEvents.Add(investmentEvent);
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result.Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(job.CandidatesJson.Length > 200_000);
        var workItem = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson);
        Assert.NotNull(workItem);
        Assert.False(workItem!.CandidateIntelligencePayloadLimited);
        Assert.True(workItem.CandidatePayloadPersistedChars >= workItem.CandidatePayloadProjectedChars);
        Assert.Equal(job.CandidatesJson.Length, workItem.CandidatePayloadPersistedChars);
        Assert.Equal(40, workItem.Candidates.Sum(x => x.CandidateIntelligence!.RecentEvents.Count));
        Assert.All(workItem.Candidates.SelectMany(x => x.CandidateIntelligence!.RecentEvents), e => Assert.Equal(8_000, e.Summary.Length));
        Assert.All(workItem.Candidates.SelectMany(x => x.CandidateIntelligence!.RecentEvents), e => Assert.Equal(2_000, e.Facts.Single().Length));
        Assert.Equal(0, workItem.CandidatePayloadTruncatedEventCount);
        Assert.Equal(0, workItem.CandidatePayloadTruncatedSummaryCount);
    }

    [Fact]
    public async Task GenerateLinksAssessmentsToTheirOwnEventWithoutCopyingDocumentEvidence()
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var ct = TestContext.Current.CancellationToken;
        var asset = await db.Assets.SingleAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var older = AddEvent("Evento anterior", now.AddDays(-30), hasAssessment: true);
        var newer = AddEvent("Evento mais recente avaliado", now.AddDays(-20), hasAssessment: true);
        AddEvent("Evento posterior sem avaliação", now.AddDays(-5), hasAssessment: false);
        var historical = AddEvent("Provento antigo", now.AddYears(-1), hasAssessment: true, InvestmentEventType.Distribution);
        await db.SaveChangesAsync(ct);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), ct);
        Assert.IsType<AcceptedResult>(result.Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(ct);
        var workItem = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        var intelligence = Assert.Single(workItem.Candidates).CandidateIntelligence!;

        Assert.Equal(3, intelligence.RecentEvents.Count);
        Assert.Equal(2, intelligence.Assessments.Count);
        Assert.DoesNotContain(intelligence.RecentEvents, x => x.EventId == historical.Id);
        Assert.DoesNotContain(intelligence.Assessments, x => x.InvestmentEventId == historical.Id);
        foreach (var source in new[] { older, newer })
        {
            var assessment = Assert.Single(intelligence.Assessments, x => x.InvestmentEventId == source.Id);
            var reference = Assert.Single(assessment.EvidenceReferences);
            Assert.Equal("PortfolioAssessment", reference.Type);
            Assert.Equal(source.OccurredAt, reference.OccurredAt);
            var storedEvent = Assert.Single(intelligence.RecentEvents, x => x.EventId == source.Id);
            Assert.Equal(source.Evidence.Single().DocumentId.ToString(), Assert.Single(storedEvent.Evidence).ReferenceId);
        }

        var prompt = ContributionIntelligencePrompt.BuildAllocationProposal(portfolio.Id, 4_000m, workItem.Candidates, []);
        const string contextMarker = "Contexto JSON:\n";
        using var context = JsonDocument.Parse(prompt[(prompt.IndexOf(contextMarker, StringComparison.Ordinal) + contextMarker.Length)..]);
        var promptAssessments = context.RootElement.GetProperty("eligibleCandidates")[0]
            .GetProperty("candidateIntelligence").GetProperty("assessments");
        Assert.Equal($"Avaliação de {newer.Summary}", promptAssessments[0].GetProperty("summary").GetString());
        Assert.Equal($"Avaliação de {older.Summary}", promptAssessments[1].GetProperty("summary").GetString());

        InvestmentEvent AddEvent(string summary, DateTimeOffset publishedAt, bool hasAssessment, InvestmentEventType eventType = InvestmentEventType.Other)
        {
            var sourceDoc = new Document(asset.Id, DocumentType.RelevantFact, publishedAt, "Teste", null, "https://example.test/doc", Guid.NewGuid().ToString());
            var analysis = new DocumentAnalysis(Guid.NewGuid(), sourceDoc.Id, "test", "test-v1", AnalysisImportance.Relevant,
                AnalysisClassification.Other, true, SuggestedAction.Monitor, summary, "Impacto", "Impacto", [asset.Ticker], 1, "{}");
            var evt = new InvestmentEvent(analysis.Id, eventType, hasAssessment ? publishedAt : null, summary, []);
            evt.AffectedAssets.Add(asset);
            evt.Evidence.Add(new(evt.Id, analysis.Id, sourceDoc.Id, $"Fonte de {summary}"));
            db.AddRange(sourceDoc, analysis, evt);
            if (hasAssessment)
                db.PortfolioAssessments.Add(new PortfolioAssessment(portfolio.Id, evt.Id, AttentionPriority.Medium, ActionRequirement.Monitor,
                    CapitalDecisionImpact.None, AssessmentStatus.Active, AssessmentUserState.Unread, $"Avaliação de {summary}", "Motivo", "Acompanhar",
                    IntelligenceConfidence.Medium, TargetAllocationKeyCalculator.Calculate(targets), PortfolioImpactAssessmentService.CurrentVersion,
                    PortfolioSnapshotKeyCalculator.Calculate(portfolio), evt.Version));
            return evt;
        }
    }

    [Theory]
    [InlineData(AssessmentStatus.Active, true)]
    [InlineData(AssessmentStatus.Closed, false)]
    public async Task GenerateKeepsOldLiquidationBlockWhileTheRadarAssessmentIsOpen(AssessmentStatus status, bool keepsBlock)
    {
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var ct = TestContext.Current.CancellationToken;
        var asset = await db.Assets.SingleAsync(ct);
        var date = DateTimeOffset.UtcNow.AddYears(-1);
        var source = new Document(asset.Id, DocumentType.RelevantFact, date, "Teste", null, "https://example.test/doc", Guid.NewGuid().ToString());
        var analysis = new DocumentAnalysis(Guid.NewGuid(), source.Id, "test", "test-v1", AnalysisImportance.Critical,
            AnalysisClassification.Other, true, SuggestedAction.Monitor, "Liquidação", "Impacto", "Impacto", [asset.Ticker], 1, "{}");
        var liquidation = new InvestmentEvent(analysis.Id, InvestmentEventType.Liquidation, date, "Liquidação", []);
        liquidation.AffectedAssets.Add(asset);
        liquidation.Evidence.Add(new(liquidation.Id, analysis.Id, source.Id, "Liquidação"));
        var assessment = new PortfolioAssessment(portfolio.Id, liquidation.Id, AttentionPriority.Critical, ActionRequirement.Review,
            CapitalDecisionImpact.Block, status, AssessmentUserState.Unread, "Liquidação", "Motivo", "Acompanhar",
            IntelligenceConfidence.High, TargetAllocationKeyCalculator.Calculate(targets), PortfolioImpactAssessmentService.CurrentVersion,
            PortfolioSnapshotKeyCalculator.Calculate(portfolio), liquidation.Version);
        db.AddRange(source, analysis, liquidation, assessment);
        await db.SaveChangesAsync(ct);

        var result = await CreateController(db).Generate(portfolio.Id, new ContributionRequest(4_000m), ct);
        Assert.IsType<AcceptedResult>(result.Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(ct);
        var workItem = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!;
        var candidate = Assert.Single(workItem.Candidates);

        Assert.Equal(keepsBlock, candidate.HasBlock);
        Assert.Equal(keepsBlock, candidate.CandidateIntelligence!.RecentEvents.Any(x => x.EventId == liquidation.Id));
        Assert.Equal(keepsBlock, candidate.CandidateIntelligence.Assessments.Any(x => x.InvestmentEventId == liquidation.Id));
        Assert.Empty(workItem.Baseline.Allocations);
        Assert.Equal(!keepsBlock, candidate.ToRuntime().EligibleForContribution);
    }

    [Fact]
    public async Task ConfirmCreatesPositionForKnownCatalogAsset()
    {
        await using var db = CreateDbContext();
        var (portfolio, _) = await SeedPortfolioAsync(db);
        var catalogAsset = new Asset("WEGE3", "WEG", AssetType.Stock, "Industrial");
        db.Assets.Add(catalogAsset);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new PortfolioTransactionsController(db).Confirm(portfolio.Id,
            new ConfirmContributionRequest(null, new[] { new ContributionPurchaseRequest(catalogAsset.Id, 10, 40) }), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
        var position = await db.PortfolioPositions.SingleAsync(x => x.AssetId == catalogAsset.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(10, position.Quantity);
        Assert.Equal(400, position.CurrentValue);
    }

    private static PrumoDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new PrumoDbContext(options);
    }

    [Fact]
    public async Task Prompts_keep_compatible_qualified_history_and_ignore_unexecuted_suggestions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDbContext();
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var asset = await db.Assets.SingleAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(now.UtcDateTime).AddMonths(-1);
        var previous = AddCompletedGuidance(db, portfolio, targets, "previous");
        previous.ReplaceAllocations([new(previous.Id, asset.Id, 125, "unexecuted", 1, "[]")]);
        void Fact(DateOnly period, FinancialFactMetric metric, decimal value, string evidence, FinancialPeriodType type)
        {
            var document = new Document(asset.Id, DocumentType.QuarterlyReport, now.AddDays(-1),
                "test", null, "https://example.test/doc", Guid.NewGuid().ToString());
            db.AddRange(document, new DocumentFinancialFact(document.Id, asset.Id, metric, period, type, value,
                "BRL", "currency", evidence, .9m));
        }
        Fact(date, FinancialFactMetric.NetIncome, 125, "Lucro recorrente consolidado", FinancialPeriodType.Quarterly);
        Fact(date.AddYears(-1), FinancialFactMetric.NetIncome, 100, "Lucro recorrente consolidado", FinancialPeriodType.Quarterly);
        Fact(date.AddYears(-1), FinancialFactMetric.NetIncome, 40, "Lucro recorrente individual", FinancialPeriodType.Quarterly);
        Fact(date.AddYears(-1), FinancialFactMetric.NetIncome, 400, "Lucro recorrente consolidado", FinancialPeriodType.Annual);
        Fact(date.AddYears(-1), FinancialFactMetric.NetIncome, 500, "Lucro líquido consolidado", FinancialPeriodType.Quarterly);
        Fact(date, FinancialFactMetric.TotalDebt, 150, "Dívida líquida", FinancialPeriodType.PointInTime);
        Fact(date.AddYears(-1), FinancialFactMetric.TotalDebt, 200, "Dívida bruta", FinancialPeriodType.PointInTime);
        await db.SaveChangesAsync(ct);
        await CreateController(db).Generate(portfolio.Id, new(400), ct);
        var job = await db.ContributionGuidanceJobs.SingleAsync(x => x.Status == ContributionGuidanceJobStatus.Queued, ct);
        var work = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        Assert.Equal(1, work.Planning!.Memory.Recommendations);
        Assert.Equal(0, work.Planning.Memory.WithPurchases);
        var intel = Assert.Single(work.Candidates).CandidateIntelligence!;
        Assert.Empty(intel.History!.Trends);
        Assert.Equal(0, intel.History.Adjustment);
        foreach (var candidate in PromptCandidates(work))
        {
            Assert.Equal(asset.Name, candidate.GetProperty("name").GetString());
            Assert.False(candidate.TryGetProperty("recentContributionCount", out _));
            var trend = Assert.Single(candidate.GetProperty("financialContext").GetProperty("localHistory")
                .GetProperty("trends").EnumerateArray());
            Assert.Equal("NetIncome.Recurring.Consolidated", trend[0].GetString());
            Assert.Equal(25, trend[3].GetDecimal());
            Assert.Equal("Quarterly", trend[4].GetString());
            Assert.Equal(100, trend[5].GetDecimal());
            Assert.Equal(125, trend[6].GetDecimal());
            Assert.Equal("BRL", trend[8].GetString());
        }
    }

    [Theory]
    [InlineData(AssetType.Stock)]
    [InlineData(AssetType.Fii)]
    public async Task Event_payments_are_per_unit_deduplicated_and_isolated_from_future_announcements_and_cash_flows(AssetType type)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDbContext();
        var portfolio = new Portfolio("Teste");
        var stock = type == AssetType.Stock;
        var asset = new Asset(stock ? "TEST3" : "TEST11", "Ativo", type, null);
        var now = DateTimeOffset.UtcNow;
        var date = new DateOnly(now.Year, now.Month, 10).AddMonths(-2);
        db.AddRange(portfolio, asset, new TargetAllocation(portfolio.Id, asset.AssetClass, 100),
            new PortfolioPosition(portfolio.Id, asset.Id, 10, 10, 10),
            new PortfolioCashFlow(portfolio.Id, PortfolioCashFlowType.Income, 800, now.AddMonths(-2), FinancialSource.Manual, asset.Id));
        void Event(string text)
        {
            var doc = new Document(asset.Id, DocumentType.Communication, now.AddMonths(-1), "test", null,
                "https://example.test/doc", Guid.NewGuid().ToString(), sourceCategory: stock ? "Aviso aos Acionistas" : "Aviso aos Cotistas",
                sourceType: stock ? null : "Rendimentos e Amortizações");
            var analysis = new DocumentAnalysis(Guid.NewGuid(), doc.Id, "test", "test", AnalysisImportance.Informative,
                AnalysisClassification.Distribution, false, SuggestedAction.NoAction, "Aviso de distribuição", "Impacto", "Impacto", [asset.Ticker], 1, "{}");
            var evt = new InvestmentEvent(analysis.Id, InvestmentEventType.Distribution, now.AddMonths(-1), "Aviso", [text]);
            evt.AffectedAssets.Add(asset);
            db.AddRange(doc, analysis, evt);
        }
        var distribution = stock ? "Dividendos pagos de R$ 0,50 por ação" : "Rendimentos pagos de R$ 0,50 por cota";
        Event($"{distribution}, pagamento em {date:dd/MM/yyyy}.");
        Event($"{distribution}, pagamento em {date:dd/MM/yyyy}.");
        Event($"{distribution}, pagamento em {date.AddMonths(4):dd/MM/yyyy}.");
        Event($"{distribution}, pagamento previsto em {date.AddDays(1):dd/MM/yyyy}.");
        Event($"Amortização. {distribution}, pagamento em {date.AddDays(2):dd/MM/yyyy}.");
        Event($"Extraordinário. {distribution}, pagamento em {date.AddDays(3):dd/MM/yyyy}.");
        Event($"Não houve pagamento. {distribution}, pagamento em {date.AddDays(4):dd/MM/yyyy}.");
        Event($"{distribution.Replace("R$", "EUR")}, pagamento em {date.AddDays(5):dd/MM/yyyy}.");
        Event($"B3SA3. {distribution}, pagamento em {date.AddDays(6):dd/MM/yyyy}.");
        Event($"{distribution.Replace("pagos", "creditados")}, pagamento em {date.AddDays(7):dd/MM/yyyy}.");
        await db.SaveChangesAsync(ct);
        await CreateController(db).Generate(portfolio.Id, new(400), ct);
        var job = await db.ContributionGuidanceJobs.SingleAsync(ct);
        var work = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        Assert.Empty(Assert.Single(work.Candidates).CandidateIntelligence!.History!.Payments());
        foreach (var candidate in PromptCandidates(work))
        {
            var payments = candidate.GetProperty("financialContext").GetProperty("localHistory").GetProperty("distributions");
            Assert.Equal(2, payments.GetArrayLength());
            Assert.Single(payments.EnumerateArray(), x => x.GetProperty("extraordinary").GetBoolean());
            Assert.All(payments.EnumerateArray(), entry =>
            {
                Assert.Equal(stock ? "Dividend" : "Income", entry.GetProperty("kind").GetString());
                Assert.Equal(1, entry.GetProperty("payments").GetInt32());
                Assert.Equal(.5m, entry.GetProperty("observedPerShare").GetDecimal());
                Assert.False(entry.TryGetProperty("annualPerShare", out _));
            });
        }
    }

    private static IEnumerable<JsonElement> PromptCandidates(ContributionGuidanceWorkItem work)
    {
        var policy = InvestorPolicy.Current with { ObservedPurchases = work.Planning?.Pace };
        var id = work.Baseline.PortfolioId;
        var amount = work.Baseline.ContributionAmount;
        var candidates = work.Candidates.Select(c => ContributionFinancialContext.AsOf(c, work.Baseline.GeneratedAt)).ToArray();
        foreach (var prompt in new[] {
            ContributionIntelligencePrompt.BuildAllocationProposal(id, amount, candidates, [], policy),
            ContributionIntelligencePrompt.BuildAllocationReview(id, amount, candidates, [], policy, CompositionProjectionEvaluator.Project(candidates, [])) })
        {
            Assert.DoesNotContain("recommendations", prompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unexecuted", prompt);
            using var doc = JsonDocument.Parse(prompt[(prompt.LastIndexOf("\n{", StringComparison.Ordinal) + 1)..]);
            yield return doc.RootElement.GetProperty("eligibleCandidates")[0].Clone();
        }
    }

    [Fact]
    public async Task Fii_history_respects_official_restatements_including_missing_revised_values()
    {
        await using var db = CreateDbContext();
        await AssertFiiHistory(db);
    }

    private static async Task AssertFiiHistory(PrumoDbContext db)
    {
        var ct = TestContext.Current.CancellationToken;
        var portfolio = new Portfolio("FII");
        var fund = new Asset("TEST11", "Fundo", AssetType.Fii, "Logística");
        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-7);
        CvmFiiMonthlyObservation Observation(DateOnly at, int version, decimal? nav, decimal? cash)
            => new(fund.Id, "12345678000123", at, version, Guid.NewGuid().ToString(), $"cvm#{version}", "1", now.AddDays(-1), 10000, nav, cash);
        db.AddRange(portfolio, fund, new PortfolioPosition(portfolio.Id, fund.Id, 10, 80, 90),
            new TargetAllocation(portfolio.Id, AssetClass.Fii, 100),
            Observation(date.AddMonths(-3), 1, 80, 200),
            Observation(date, 1, 85, 150), Observation(date, 2, 100, null),
            new AssetPrice(fund.Id, date.AddDays(6), 90, "BRL", "test", now.AddDays(-1)));
        await db.SaveChangesAsync(ct);
        Assert.IsType<AcceptedResult>((await CreateController(db).Generate(portfolio.Id, new(900), ct)).Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(x => x.PortfolioId == portfolio.Id, ct);
        var saved = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!;
        var history = saved.Candidates.Single(c => c.Identity.AssetId == fund.Id).CandidateIntelligence!.History!;
        Assert.Equal(.9m, Assert.Single(history.Multiples).Value);
        Assert.Equal(25m, history.Trends.Single(t => t.Metric == "NAVPerShare").ChangePercent);
        Assert.DoesNotContain(history.Trends, t => t.Metric == "Cash");
        Assert.Null(saved.Planning!.Pace.MonthlyAmount);
    }

    [RelationalFact]
    public async Task Historical_recommendations_and_fundamentals_are_projected_in_postgresql()
    {
        await using var fixture = await ContributionJobLeaseTests.Fixture.CreateAsync();
        await using var db = fixture.CreateDb();
        await AssertContributionHistory(db);
        db.ChangeTracker.Clear();
        await AssertFiiHistory(db);
    }

    [Fact]
    public async Task History_is_frozen_on_generation_and_replays_linked_purchases_against_the_original_portfolio()
    {
        await using var db = CreateDbContext();
        await AssertContributionHistory(db);
    }

    private static async Task AssertContributionHistory(PrumoDbContext db)
    {
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var stock = await db.Assets.SingleAsync(ct);
        var fund = new Asset("FUND11", "Fundo", AssetType.Fii, "Logística");
        db.Assets.Add(fund);
        var snapshot = new { Candidates = new[] {
            new { Identity = CandidateIdentity.Known(stock.Id), CurrentValue = 800m, AssetClass = AssetClass.BrazilianStock, TargetClassWeight = 50m },
            new { Identity = CandidateIdentity.Known(fund.Id), CurrentValue = 200m, AssetClass = AssetClass.Fii, TargetClassWeight = 50m }
        }};
        var previous = AddCompletedGuidance(db, portfolio, targets, "previous", candidatesJson: JsonSerializer.Serialize(snapshot));
        previous.ReplaceAllocations([new(previous.Id, fund.Id, 200m, "test", 1, "[]")]);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var month = new DateTimeOffset(now.Year, now.Month, 10, 12, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 3; i++)
        {
            var buy = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Buy, month.AddMonths(-i),
                i == 1 ? previous.Id : null, 100m * i);
            buy.Items.Add(new(buy.Id, fund.Id, i, 100m));
            db.PortfolioTransactions.Add(buy);
        }
        db.AssetFundamentalSnapshots.AddRange(
            new(stock.Id, today.AddYears(-1), FinancialPeriodType.Annual, revenue: 100, netIncome: 10),
            new(stock.Id, today, FinancialPeriodType.Annual, revenue: 120, netIncome: 14));
        await db.SaveChangesAsync(ct);
        var controller = CreateController(db);
        Assert.IsType<AcceptedResult>((await controller.Generate(portfolio.Id, new(400), ct)).Result);
        var job = await db.ContributionGuidanceJobs.SingleAsync(x => x.PortfolioId == portfolio.Id && x.Status == ContributionGuidanceJobStatus.Queued, ct);
        var work = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        var planning = Assert.IsType<ContributionPlanningContext>(work.Planning);
        Assert.Equal(3, planning.Pace.ActiveMonths);
        Assert.Equal(200m, planning.Pace.MonthlyAmount);
        Assert.Equal(1, planning.Memory.Recommendations);
        Assert.Equal(1, planning.Memory.ComparableExecutions);
        Assert.Equal(200m, planning.Memory.Suggested);
        Assert.Equal(100m, planning.Memory.Executed);
        Assert.Equal(26.67m, planning.Memory.AverageSuggestedGain);
        Assert.Equal(14.55m, planning.Memory.AverageExecutedGain);
        var saved = await db.ContributionGuidances.SingleAsync(x => x.Id == job.ContributionGuidanceId, ct);
        var decision = new PortfolioDecisionService().DecideDeterministically(400, work.Candidates, planning: planning);
        Prumo.Worker.ContributionGuidanceWorker.ApplyFallback(saved, decision, "test", "deterministic-configured", work, "deterministic-configured");
        db.ContributionGuidanceAllocations.AddRange(saved.Allocations);
        job.Start();
        job.Complete();
        await db.SaveChangesAsync(ct);
        var response = Assert.IsType<OkObjectResult>((await controller.Get(portfolio.Id, saved.Id, ct)).Result);
        var json = JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web);
        Assert.Equal(6, json.GetProperty("planning").GetProperty("outlook").GetProperty("months").GetArrayLength());
        Assert.Equal(2, json.GetProperty("financialHistory")[0].GetProperty("history").GetProperty("trends").GetArrayLength());
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(42, false)]
    public async Task CompletedComparisonUsesSavedPositionAndOnlyMatchingLatestClose(int close, bool matches)
    {
        await using var db = CreateDbContext();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, _) = await SeedPortfolioAsync(db);
        var position = Assert.Single(portfolio.Positions);
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        db.Add(new AssetPrice(position.AssetId, date.AddDays(-1), 40, "BRL", "test", now));
        db.Add(new AssetPrice(position.AssetId, date, close, "BRL", "test", now));
        await db.SaveChangesAsync(ct);

        var controller = CreateController(db);
        await controller.Generate(portfolio.Id, new ContributionRequest(400m), ct);
        var job = await db.ContributionGuidanceJobs.SingleAsync(ct);
        job.Start();
        job.Complete();
        db.Add(new PersistedContributionGuidanceAllocation(job.ContributionGuidanceId, position.AssetId, 400m, "PETR4", 1, "[]"));
        position.Update(20, 35, 50);
        await db.SaveChangesAsync(ct);

        var response = Assert.IsType<OkObjectResult>((await controller.GetLatest(portfolio.Id, ct)).Result);
        var json = JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web);
        var comparison = json.GetProperty("allocations")[0].GetProperty("priceComparison");
        Assert.Equal(30m, comparison.GetProperty("averagePrice").GetDecimal());
        Assert.Equal(40m, comparison.GetProperty("unitPrice").GetDecimal());
        Assert.Equal(35m, comparison.GetProperty("projectedAveragePrice").GetDecimal());
        Assert.Equal(matches ? date.ToString("yyyy-MM-dd") : null, comparison.GetProperty("matchingCloseDate").GetString());
    }

    [Theory]
    [InlineData(4, 30, false, false)]
    [InlineData(10, 35, false, false)]
    [InlineData(10, 30, true, false)]
    [InlineData(10, 30, false, true)]
    public async Task PriceComparisonRequiresConsistentLedger(int quantity, int price, bool split, bool verified)
    {
        await using var db = CreateDbContext();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, _) = await SeedPortfolioAsync(db);
        var position = Assert.Single(portfolio.Positions);
        var buy = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Buy, DateTimeOffset.UtcNow.AddDays(-1),
            null, quantity * price);
        buy.Items.Add(new(buy.Id, position.AssetId, quantity, price));
        db.Add(buy);
        if (split)
            db.Add(new AssetCorporateAction(position.AssetId, CorporateActionType.StockSplit,
                DateOnly.FromDateTime(DateTime.UtcNow), FinancialDatePrecision.Exact, 2, 1, FinancialSource.Manual));
        await db.SaveChangesAsync(ct);
        await CreateController(db).Generate(portfolio.Id, new(400), ct);
        var job = await db.ContributionGuidanceJobs.SingleAsync(ct);
        var work = JsonSerializer.Deserialize<PersistedContributionGuidanceWorkItem>(job.CandidatesJson)!.ToRuntime();
        var candidate = Assert.Single(work.Candidates);
        Assert.Equal(40m, candidate.UnitPrice);
        Assert.Equal(verified, candidate.ComparePrice(400) != null);
        var projection = CompositionProjectionEvaluator.Project(work.Candidates, [new CandidateAllocation(position.AssetId, 400)]);
        var proposal = ContributionIntelligencePrompt.BuildAllocationProposal(portfolio.Id, 400, work.Candidates, []);
        var review = ContributionIntelligencePrompt.BuildAllocationReview(portfolio.Id, 400, work.Candidates, [], InvestorPolicy.Current, projection);
        foreach (var prompt in new[] { proposal, review })
            Assert.Equal(verified, prompt.Contains("\"priceComparison\":", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PortfolioImpactIsSeparateFromInvestorConclusion()
    {
        await using var db = CreateDbContext();
        var ct = TestContext.Current.CancellationToken;
        var (portfolio, targets) = await SeedPortfolioAsync(db);
        var guidance = AddCompletedGuidance(db, portfolio, targets, "R4-9.2");
        const string thesis = "Prefiro aguardar.\n\n## Riscos\nA dívida subiu.\n\nSem vantagem de preço demonstrada.";
        const string impact = "O peso da classe passaria de 40% para 41%.";
        guidance.UpdateIntelligence("AI", "test", "IntelligenceAvailable", thesis,
            JsonSerializer.Serialize(new { selectionMode = "ai-constrained-allocation", balanceReason = "NoAction", portfolioImpact = new[] { impact } }));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var response = Assert.IsType<OkObjectResult>((await CreateController(db).Get(portfolio.Id, guidance.Id, ct)).Result);
        var json = JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web);
        Assert.Equal(thesis, Assert.Single(json.GetProperty("reasons").EnumerateArray()).GetString());
        Assert.Equal(thesis, json.GetProperty("reasoning").GetString());
        Assert.Equal("NoAction", json.GetProperty("analysis").GetProperty("balanceReason").GetString());
        Assert.Equal(impact, Assert.Single(json.GetProperty("portfolioImpact").EnumerateArray()).GetString());
    }

    private static async Task<(Portfolio Portfolio, IReadOnlyList<TargetAllocation> Targets)> SeedPortfolioAsync(PrumoDbContext db)
    {
        var portfolio = new Portfolio("Carteira de teste");
        var asset = new Asset("PETR4", "Petrobras", AssetType.Stock, "Energia");
        var position = new PortfolioPosition(portfolio.Id, asset.Id, 10m, 30m, 40m);
        var target = new TargetAllocation(portfolio.Id, AssetClass.BrazilianStock, 100m);
        db.AddRange(portfolio, asset, position, target);
        await db.SaveChangesAsync();
        return (portfolio, new[] { target });
    }

    private static PersistedContributionGuidance AddCompletedGuidance(
        PrumoDbContext db,
        Portfolio portfolio,
        IReadOnlyList<TargetAllocation> targets,
        string engineVersion,
        string? intelligenceContextKey = null,
        string candidatesJson = "{}",
        string reasoning = "Resultado de teste.")
    {
        var guidance = new PersistedContributionGuidance(
            portfolio.Id,
            4_000m,
            PortfolioSnapshotKeyCalculator.Calculate(portfolio),
            TargetAllocationKeyCalculator.Calculate(targets)!,
            intelligenceContextKey ?? ContributionIntelligenceContextKeyCalculator.Calculate(Array.Empty<GuidanceAssessment>()),
            engineVersion,
            "test-provider",
            "test-model",
            "IntelligenceAvailable",
            reasoning,
            "{}");
        var job = new ContributionGuidanceJob(portfolio.Id, guidance.Id, candidatesJson);
        job.Start();
        job.Complete();
        db.AddRange(guidance, job);
        return guidance;
    }

    private static ContributionGuidanceController CreateController(PrumoDbContext db)
    {
        var current = new PortfolioAssessmentCurrentService(
            db,
            new PortfolioImpactAssessmentService(),
            new PortfolioAssessmentFreshnessEvaluator(),
            NullLogger<PortfolioAssessmentCurrentService>.Instance);
        return new ContributionGuidanceController(db, current, assetMetadataCatalog: new AssetMetadataCatalogSyncService(db));
    }
}
