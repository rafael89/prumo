using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prumo.Application.Abstractions;
using Prumo.Application.Contributions;
using Prumo.Application.Explainability;
using Prumo.Application.Portfolio;
using Prumo.Application.Radar;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Prumo.Infrastructure.Reconciliation;

namespace Prumo.Api.Services;

public sealed class ContributionContextBuilder(PrumoDbContext db, PortfolioAssessmentCurrentService current, TransactionReconciliationService? canonical = null)
{
    private static readonly TimeSpan RecentContributionWindow = TimeSpan.FromDays(90);

    public async Task<ContributionContext> BuildAsync(Portfolio portfolio, IReadOnlyList<TargetAllocation> targets, decimal amount, CancellationToken ct)
    {
        var portfolioId = portfolio.Id;
        var now = DateTimeOffset.UtcNow;
        var recentSince = now.Subtract(RecentContributionWindow);
        var eventCutoff = ContributionEventContext.Cutoff(now);
        var canonicalTransactions = await (canonical ?? new TransactionReconciliationService(db)).Canonical(portfolioId, ct);
        var purchaseHistoryByAsset = canonicalTransactions
            .Where(x => x.Type == nameof(PortfolioTransactionType.Buy))
            .SelectMany(transaction => transaction.Items.Select(item => item.AssetId))
            .GroupBy(assetId => assetId)
            .ToDictionary(group => group.Key, group => group.Count());
        var recentPurchases = canonicalTransactions
            .Where(x => x.Type == nameof(PortfolioTransactionType.Buy) && x.OccurredAt >= recentSince)
            .ToList();
        var recentByAsset = recentPurchases.SelectMany(transaction => transaction.Items.Select(item => new
            {
                item.AssetId,
                Amount = item.Quantity * item.UnitPrice,
                transaction.OccurredAt
            }))
            .GroupBy(x => x.AssetId)
            .ToDictionary(x => x.Key, x => new
            {
                Amount = decimal.Round(x.Sum(item => item.Amount), 2),
                Count = x.Count(),
                LastOccurredAt = x.Max(item => item.OccurredAt)
            });
        var classTotals = portfolio.Positions.Where(x => x.Asset is not null && x.CurrentValue.HasValue)
            .GroupBy(x => x.Asset!.AssetClass)
            .ToDictionary(x => x.Key, x => x.Sum(position => position.CurrentValue!.Value));
        var sectorTotals = portfolio.Positions.Where(x => x.Asset is not null && x.CurrentValue.HasValue)
            .GroupBy(x => new { AssetClass = x.Asset!.AssetClass, Sector = NormalizeSector(x.Asset.Sector) })
            .ToDictionary(x => x.Key, x => x.Sum(position => position.CurrentValue!.Value));

        var health = new PortfolioHealthCalculator().Calculate(portfolio, targets);
        var requiresRebalance = health.AllocationDeviations.Any(x => x.Direction == AllocationDeviationDirection.Underweight);
        var total = portfolio.Positions.Sum(x => x.CurrentValue ?? 0);
        // Posições zeradas permanecem no cadastro/histórico, mas não podem
        // receber novos aportes até que uma importação as reative.
        var existingPositions = portfolio.Positions.Where(x => x.Asset is not null && x.CurrentValue is > 0)
            .Select(x =>
            {
                var asset = x.Asset!;
                var recent = recentByAsset.GetValueOrDefault(x.AssetId);
                var sector = NormalizeSector(asset.Sector);
                var sectorValue = sector.Length == 0 ? 0 : sectorTotals.GetValueOrDefault(new { AssetClass = asset.AssetClass, Sector = sector });
                var sectorWeight = sector.Length == 0 || classTotals.GetValueOrDefault(asset.AssetClass) <= 0
                    ? 100
                    : sectorValue / classTotals[asset.AssetClass] * 100m;
                var deviation = health.AllocationDeviations.FirstOrDefault(x => x.AssetClass == asset.AssetClass);
                var allocationNeedScore = requiresRebalance ? ScoreNeed(deviation?.TargetPercentage ?? 0, deviation?.CurrentPercentage ?? 0) : 0m;
                var fundType = SectorExposureSemantics.InferFundType(asset.AssetType, asset.Sector);
                var diversificationScore = SectorExposureSemantics.IsFundOfFunds(fundType, asset.Sector) || sector.Length == 0 ? 0 : Math.Clamp(100m - sectorWeight, 0, 100);
                var underweightScore = Math.Clamp(100m - (total == 0 ? 0 : x.CurrentValue!.Value / total * 100m), 0, 100);
                var recentPenalty = recent is null ? 0 : Math.Clamp(25m + recent.Amount / Math.Max(total, 1m) * 100m, 0, 100);
                var isEstablishing = recent is not null
                    && purchaseHistoryByAsset.GetValueOrDefault(x.AssetId) <= 1
                    && total > 0
                    && x.CurrentValue!.Value / total * 100m < 2m;
                return new GuidancePosition(x.AssetId, asset.Ticker, asset.AssetClass, x.CurrentValue!.Value,
                    total == 0 ? 0 : x.CurrentValue.Value / total * 100m, asset.AssetType, asset.Sector,
                    recent?.Amount ?? 0, recent?.Count ?? 0, recent?.LastOccurredAt, sectorWeight, true,
                    allocationNeedScore, diversificationScore, underweightScore, recentPenalty,
                    asset.SectorCategory, asset.GeographicExposureCoverage,
                    asset.GeographicExposures.Select(e => new KnownGeographicExposure(e.CountryCode, e.Percentage, e.Source.ToString(), e.SourceReference, e.ObservedAt)).ToArray(),
                    asset.EconomicCurrencyExposureCoverage,
                    asset.CurrencyExposures.Select(e => new KnownCurrencyExposure(e.CurrencyCode, e.Percentage, e.Source.ToString(), e.SourceReference, e.ObservedAt)).ToArray(),
                    asset.ListingCountryCode, asset.TradingCurrency, DocumentFinancialQualityResolver.Resolve(asset))
                {
                    FundType = fundType,
                    UnderlyingSectorExposure = SectorExposureSemantics.IsFundOfFunds(fundType, asset.Sector) ? UnderlyingSectorExposure.Unavailable : new(UnderlyingSectorExposureStatus.Available),
                    IsEstablishingPosition = isEstablishing
                };
            }).ToList();
        var positionAssetIds = portfolio.Positions.Select(x => x.AssetId).ToHashSet();
        var targetClasses = targets.Select(x => x.AssetClass).ToHashSet();
        var catalogCandidates = await db.Assets.AsNoTracking().WithContributionFinancials(db)
            .Include(x => x.GeographicExposures).Include(x => x.CurrencyExposures)
            .Where(x => x.IsActive && (targetClasses.Contains(x.AssetClass) || targetClasses.Contains(AssetClass.International) && x.AssetType == AssetType.Etf) && !positionAssetIds.Contains(x.Id))
            .OrderBy(x => x.Ticker)
            .ToListAsync(ct);
        var positions = existingPositions.Concat(catalogCandidates.Select(asset =>
        {
            var deviation = health.AllocationDeviations.FirstOrDefault(x => x.AssetClass == asset.AssetClass);
            var assetClass = asset.AssetType == AssetType.Etf ? AssetClass.International : asset.AssetClass;
            var fundType = SectorExposureSemantics.InferFundType(asset.AssetType, asset.Sector);
            return new GuidancePosition(asset.Id, asset.Ticker, assetClass, 0, 0, asset.AssetType, asset.Sector,
                HasPosition: false, AllocationNeedScore: requiresRebalance ? ScoreNeed(deviation?.TargetPercentage ?? 0, deviation?.CurrentPercentage ?? 0) : 0m,
                UnderweightScore: 100, SectorCategory: asset.SectorCategory,
                GeographicExposureCoverage: asset.GeographicExposureCoverage,
                GeographicExposures: asset.GeographicExposures.Select(e => new KnownGeographicExposure(e.CountryCode, e.Percentage, e.Source.ToString(), e.SourceReference, e.ObservedAt)).ToArray(),
                EconomicCurrencyExposureCoverage: asset.EconomicCurrencyExposureCoverage,
                CurrencyExposures: asset.CurrencyExposures.Select(e => new KnownCurrencyExposure(e.CurrencyCode, e.Percentage, e.Source.ToString(), e.SourceReference, e.ObservedAt)).ToArray(),
                ListingCountryCode: asset.ListingCountryCode, TradingCurrency: asset.TradingCurrency, FinancialSnapshot: DocumentFinancialQualityResolver.Resolve(asset))
            { FundType = fundType, UnderlyingSectorExposure = SectorExposureSemantics.IsFundOfFunds(fundType, asset.Sector) ? UnderlyingSectorExposure.Unavailable : new(UnderlyingSectorExposureStatus.Available) };
        })).ToList();
        var ids = positions.Select(x => x.AssetId).ToHashSet();
        var assessments = await db.PortfolioAssessments.AsNoTracking().AsSplitQuery()
            .Include(x => x.InvestmentEvent!).ThenInclude(x => x.AffectedAssets)
            .Include(x => x.InvestmentEvent!).ThenInclude(x => x.DocumentAnalysis!).ThenInclude(x => x.Document)
            .Include(x => x.InvestmentEvent!).ThenInclude(x => x.Evidence)
            .Where(x => x.PortfolioId == portfolioId
                && (x.InvestmentEvent!.DocumentAnalysis!.Importance == AnalysisImportance.Critical
                    || x.InvestmentEvent.DocumentAnalysis.Importance == AnalysisImportance.Relevant
                    || x.InvestmentEvent.RadarDetails != null)
                && x.InvestmentEvent.AffectedAssets.Any(a => ids.Contains(a.Id))).ToListAsync(ct);
        assessments = (await current.EnsureFreshAsync(portfolio, targets, assessments, ct))
            .Where(x => x.InvestmentEvent is { } source && x.Status != AssessmentStatus.Closed
                && (RadarAttentionNowPolicy.RequiresAttention(x) || x.CapitalDecisionImpact == CapitalDecisionImpact.Favor
                    || (EventDate(source) >= eventCutoff && EventDate(source) <= now)))
            .ToList();

        var inputs = assessments.Where(x => x.InvestmentEvent is not null)
            .SelectMany(x => x.InvestmentEvent!.AffectedAssets.Where(a => ids.Contains(a.Id)).Select(a => new GuidanceAssessment(
                a.Id, x.CapitalDecisionImpact, x.Status, x.InvestmentEvent.Evidence.FirstOrDefault()?.Reference, x.AssessmentVersion,
                x.AttentionPriority, x.ActionRequirement, x.Summary, x.WhyItMatters, x.SuggestedBehavior, ConfidenceValue(x.Confidence), x.Id))).ToList();
        var classBudgets = ContributionGuidanceCalculator.ClassBudgets(amount, health, positions);
        var blockedAssetIds = inputs.Where(x => x.Impact == CapitalDecisionImpact.Block).Select(x => x.AssetId).ToHashSet();
        var contextualAssetIds = positions.Where(x => !blockedAssetIds.Contains(x.AssetId)
                && classBudgets.GetValueOrDefault(x.AssetClass) > 0)
            .Select(x => x.AssetId).ToHashSet();
        var eventsByAssessment = assessments.ToDictionary(x => x.Id, x => x.InvestmentEvent!);
        var assessmentEventIds = assessments.Select(x => x.InvestmentEventId).ToHashSet();
        var recentEvents = await db.InvestmentEvents.AsNoTracking().AsSplitQuery()
            .Include(x => x.AffectedAssets)
            .Include(x => x.Evidence)
            .Where(x => !assessmentEventIds.Contains(x.Id)
                && x.AffectedAssets.Any(a => contextualAssetIds.Contains(a.Id))
                && ((DateTimeOffset?)x.DocumentAnalysis!.Document!.PublishedAt ?? x.OccurredAt) >= eventCutoff
                && ((DateTimeOffset?)x.DocumentAnalysis!.Document!.PublishedAt ?? x.OccurredAt) <= now)
            .Select(x => new { Event = x, PublishedAt = (DateTimeOffset?)x.DocumentAnalysis!.Document!.PublishedAt })
            .ToListAsync(ct);

        var deviations = health.AllocationDeviations.GroupBy(x => x.AssetClass).ToDictionary(x => x.Key, x => x.First());
        var assetsById = portfolio.Positions.Where(x => x.Asset is not null).Select(x => x.Asset!).Concat(catalogCandidates).DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        var publicationDates = recentEvents.ToDictionary(x => x.Event.Id, x => x.PublishedAt);
        var eventsByAsset = recentEvents.Where(x => !TradingAlertPolicy.IsExpired(x.Event.RadarDetails, now))
            .SelectMany(x => x.Event.AffectedAssets.Where(a => contextualAssetIds.Contains(a.Id)).Select(a => (a.Id, x.Event)))
            .Concat(eventsByAssessment.Values.DistinctBy(e => e.Id).SelectMany(e => e.AffectedAssets.Where(a => ids.Contains(a.Id)).Select(a => (a.Id, Event: e))))
            .ToLookup(x => x.Id, x => x.Event);
        var inputsByAsset = inputs.ToLookup(x => x.AssetId);
        var prices = portfolio.Positions.Where(x => x.CurrentPrice > 0)
            .ToDictionary(x => x.AssetId, x => x.CurrentPrice!.Value);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var catalogIds = catalogCandidates.Select(x => x.Id).ToArray();
        var holdings = portfolio.Positions.ToDictionary(x => x.AssetId);
        var quoteIds = catalogIds.Concat(prices.Keys).Distinct().ToArray();
        var closeDates = new Dictionary<Guid, DateOnly>();
        if (quoteIds.Length > 0)
        {
            var latest = await db.AssetPrices.AsNoTracking()
                .Where(x => quoteIds.Contains(x.AssetId) && x.Currency == "BRL" && x.PriceDate <= today && x.FetchedAt <= now)
                .GroupBy(x => x.AssetId)
                .Select(g => g.OrderByDescending(x => x.PriceDate).ThenByDescending(x => x.FetchedAt).ThenBy(x => x.Id).First())
                .ToListAsync(ct);
            foreach (var price in latest)
            {
                if (!holdings.ContainsKey(price.AssetId)) prices[price.AssetId] = price.Close;
                if (prices.GetValueOrDefault(price.AssetId) == price.Close)
                    closeDates[price.AssetId] = price.PriceDate;
            }
        }
        var candidates = positions.Select(position =>
        {
            var contexts = inputsByAsset[position.AssetId].Select(x =>
            {
                var sourceEvent = eventsByAssessment[x.AssessmentId];
                return new ContributionAssessmentContext(
                    x.AttentionPriority.ToString(), x.ActionRequirement.ToString(), x.Impact.ToString(), x.Summary, x.WhyItMatters,
                    x.SuggestedBehavior, x.Confidence,
                    [new EvidenceReference("PortfolioAssessment", $"{x.AssessmentId}:{x.AssessmentVersion}", "Avaliação do Radar",
                        OccurredAt: sourceEvent.OccurredAt ?? EventDate(sourceEvent))])
                { InvestmentEventId = sourceEvent.Id };
            }).ToArray();
            var deviation = deviations.GetValueOrDefault(position.AssetClass);
            var candidate = new ContributionCandidate(CandidateIdentity.Known(position.AssetId), position.Ticker, position.AssetClass, position.CurrentValue, position.CurrentWeight,
                deviation?.CurrentPercentage ?? 0, deviation?.TargetPercentage ?? 0, classBudgets.GetValueOrDefault(position.AssetClass),
                blockedAssetIds.Contains(position.AssetId), contexts,
                position.AssetType, position.Sector, position.RecentContributionAmount, position.RecentContributionCount,
                position.LastContributionAt, position.SectorWeightWithinClass, position.HasPosition,
                position.AllocationNeedScore, position.DiversificationScore, position.UnderweightScore,
                position.RecentContributionPenalty, position.SectorCategory, position.GeographicExposureCoverage,
                position.GeographicExposures, position.EconomicCurrencyExposureCoverage, position.CurrencyExposures,
                position.ListingCountryCode, position.TradingCurrency, position.FinancialSnapshot)
            {
                UnitPrice = position.AssetType is AssetType.Stock or AssetType.Fii or AssetType.Etf
                    && (position.TradingCurrency is null or "BRL") && decimal.Round(prices.GetValueOrDefault(position.AssetId), 2) is > 0 and var price
                    ? price : null,
                PositionCost = holdings.TryGetValue(position.AssetId, out var holding) && holding.Quantity > 0 && holding.AveragePrice > 0
                    ? new(holding.Quantity, holding.AveragePrice) : null,
                MatchingCloseDate = closeDates.TryGetValue(position.AssetId, out var date) ? date : null,
                FundType = position.FundType,
                UnderlyingSectorExposure = position.UnderlyingSectorExposure,
                IsEstablishingPosition = position.IsEstablishingPosition
            };
            return candidate with
            {
                CandidateIntelligence = CandidateIntelligenceBuilder.Build(
                    candidate,
                    assetsById[position.AssetId],
                    eventsByAsset[position.AssetId].ToList(), contexts, now, publicationDates)
            };
        }).ToArray();

        candidates = await ContributionHistoryQueries.EnrichAsync(db, candidates, assetsById, now, ct);
        var planning = await ContributionPlanningQueries.BuildAsync(db, portfolioId, canonicalTransactions, candidates, health, now, ct);
        var baseline = new ContributionGuidanceCalculator().Calculate(new(portfolioId, amount, health, positions, inputs), candidates, planning);
        var intelligenceContextKey = ContributionIntelligenceContextKeyCalculator.Calculate(inputs, candidates);
        return new(intelligenceContextKey, baseline, positions, candidates, planning);
    }

    private static decimal ConfidenceValue(IntelligenceConfidence confidence) => confidence switch
    {
        IntelligenceConfidence.High => 0.9m,
        IntelligenceConfidence.Medium => 0.7m,
        _ => 0.4m
    };

    private static string NormalizeSector(string? sector) => string.IsNullOrWhiteSpace(sector) ? string.Empty : sector.Trim().ToUpperInvariant();

    private static DateTimeOffset? EventDate(InvestmentEvent evt) => evt.DocumentAnalysis?.Document?.PublishedAt ?? evt.OccurredAt;

    public static PersistedContributionGuidanceWorkItem BuildPersistableWorkItem(ContributionGuidance baseline, IReadOnlyList<GuidancePosition> positions, IReadOnlyList<ContributionCandidate> candidates, ContributionPlanningContext? planning = null)
    {
        const int physicalLimit = int.MaxValue;
        var full = new ContributionGuidanceWorkItem(baseline, positions, candidates, Planning: planning);
        var originalChars = JsonSerializer.Serialize(full).Length;

        var projectedCandidates = candidates.Select(ProjectForR5).ToArray();
        var projected = new PersistedContributionGuidanceWorkItem(
            PersistedContributionBaseline.From(baseline), projectedCandidates.Select(PersistedContributionCandidate.From).ToArray(), Planning: planning);
        var projectedChars = JsonSerializer.Serialize(projected).Length;
        var selected = projected;
        var persistedChars = projectedChars;
        var reductionPercent = originalChars == 0 ? 0 : decimal.Round((originalChars - persistedChars) * 100m / originalChars, 2);
        selected = selected with
        {
            CandidatePayloadOriginalChars = originalChars,
            CandidatePayloadProjectedChars = projectedChars,
            CandidatePayloadPersistedChars = persistedChars,
            CandidatePayloadReductionPercent = reductionPercent,
            CandidatePayloadTruncatedEventCount = 0,
            CandidatePayloadTruncatedSummaryCount = 0
        };
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var serializedLength = JsonSerializer.Serialize(selected).Length;
            if (serializedLength == selected.CandidatePayloadPersistedChars) break;
            selected = selected with { CandidatePayloadPersistedChars = serializedLength };
            persistedChars = serializedLength;
        }
        persistedChars = JsonSerializer.Serialize(selected).Length;
        // Only guard the provider/runtime maximum; database size is no longer
        // used to decide whether decision context is removed.
        if (persistedChars >= physicalLimit)
            throw new InvalidOperationException($"O contexto de candidatos excede o limite físico de {physicalLimit} caracteres mesmo após a projeção e a compactação técnica.");
        return selected with { CandidatePayloadPersistedChars = persistedChars };
    }

    private static ContributionCandidate ProjectForR5(ContributionCandidate candidate) => candidate with
    {
        CurrentAssessments = Array.Empty<ContributionAssessmentContext>(),
        CandidateIntelligence = candidate.CandidateIntelligence is null ? null : CandidateIntelligenceBuilder.ProjectForR5(candidate.CandidateIntelligence)
    };

    private static decimal ScoreNeed(decimal target, decimal current) => Math.Clamp((target - current) * 5m, 0, 100);

}

public sealed record ContributionContext(string IntelligenceContextKey, ContributionGuidance Baseline, IReadOnlyList<GuidancePosition> Positions, IReadOnlyList<ContributionCandidate> Candidates, ContributionPlanningContext? Planning = null);
