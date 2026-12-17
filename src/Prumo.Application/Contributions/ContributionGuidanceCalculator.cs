using Prumo.Application.Portfolio;
using Prumo.Application.Abstractions;
using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public sealed record GuidancePosition(
    Guid AssetId,
    string Ticker,
    AssetClass AssetClass,
    decimal CurrentValue,
    decimal CurrentWeight,
    AssetType AssetType = AssetType.Other,
    string? Sector = null,
    decimal RecentContributionAmount = 0,
    int RecentContributionCount = 0,
    DateTimeOffset? LastContributionAt = null,
    decimal SectorWeightWithinClass = 100,
    bool HasPosition = true,
    decimal AllocationNeedScore = 0,
    decimal DiversificationScore = 0,
    decimal UnderweightScore = 0,
    decimal RecentContributionPenalty = 0,
    EconomicSector? SectorCategory = null,
    ExposureCoverage GeographicExposureCoverage = ExposureCoverage.Unavailable,
    IReadOnlyList<KnownGeographicExposure>? GeographicExposures = null,
    ExposureCoverage EconomicCurrencyExposureCoverage = ExposureCoverage.Unavailable,
    IReadOnlyList<KnownCurrencyExposure>? CurrencyExposures = null,
    string? ListingCountryCode = null,
    string? TradingCurrency = null,
    CandidateFinancialSnapshot? FinancialSnapshot = null)
{
    public bool IsEstablishingPosition { get; init; }
    public FundType FundType { get; init; } = FundType.Unknown;
    private UnderlyingSectorExposure? _underlyingSectorExposure;
    public UnderlyingSectorExposure UnderlyingSectorExposure
    {
        get => _underlyingSectorExposure ?? (SectorExposureSemantics.IsFundOfFunds(FundType, Sector) || string.IsNullOrWhiteSpace(Sector)
            ? Prumo.Application.Contributions.UnderlyingSectorExposure.Unavailable : new(UnderlyingSectorExposureStatus.Available));
        init => _underlyingSectorExposure = value;
    }
    public bool IsSectorDiversificationKnown => !SectorExposureSemantics.IsFundOfFunds(FundType, Sector) && !string.IsNullOrWhiteSpace(Sector);
    public decimal EffectiveDiversificationScore => DiversificationScore > 0 ? DiversificationScore : IsSectorDiversificationKnown ? Math.Clamp(100m - SectorWeightWithinClass, 0, 100) : 0;
    public decimal DecisionScore => AllocationNeedScore * 0.25m
        + EffectiveDiversificationScore * 0.20m
        + UnderweightScore * 0.15m
        + (100m - ContributionRecency.Penalty(RecentContributionPenalty, RecentContributionCount, LastContributionAt, IsEstablishingPosition, CurrentWeight)) * 0.15m;
}
public sealed record GuidanceAssessment(Guid AssetId, CapitalDecisionImpact Impact, AssessmentStatus Status, string? Evidence, string AssessmentVersion, AttentionPriority AttentionPriority = AttentionPriority.Low, ActionRequirement ActionRequirement = ActionRequirement.None, string Summary = "", string WhyItMatters = "", string SuggestedBehavior = "", decimal Confidence = 0, Guid AssessmentId = default);
public sealed record ContributionGuidanceInput(Guid PortfolioId, decimal ContributionAmount, PortfolioHealthResult Health, IReadOnlyList<GuidancePosition> Positions, IReadOnlyList<GuidanceAssessment> Assessments);
public sealed record ContributionAllocation(Guid? AssetId, string Ticker, AssetClass AssetClass, decimal Amount, string Reason, IReadOnlyList<string> Evidence, CandidateIdentity? CandidateIdentity = null)
{
    public CandidateIdentity Identity => CandidateIdentity ?? Prumo.Application.Abstractions.CandidateIdentity.Known(AssetId!.Value);
}
public sealed record AvoidedCandidate(Guid AssetId, string Ticker, AssetClass AssetClass, ContributionAvoidanceReasonType ReasonType, string Reason, IReadOnlyList<string> Evidence);
public sealed record ContributionGuidance(ContributionGuidanceStatus Status, Guid PortfolioId, decimal ContributionAmount, IReadOnlyList<ContributionAllocation> Allocations, IReadOnlyList<AvoidedCandidate> AvoidedCandidates, decimal UnallocatedAmount, ContributionAllocationStyle AllocationStyle, IReadOnlyList<string> Reasons, IReadOnlyList<string> Evidence, string PortfolioHealthPolicyVersion, IReadOnlyList<string> AssessmentVersions, DateTimeOffset GeneratedAt)
{
    public decimal RequestedAmount => ContributionAmount;
    public decimal AllocatedAmount => Allocations.Sum(x => x.Amount) + ClassAllocations.Sum(x => x.Amount);
    public IReadOnlyList<ContributionClassAllocation> ClassAllocations { get; init; } = Array.Empty<ContributionClassAllocation>();
}
public sealed record ContributionClassAllocation(AssetClass AssetClass, decimal Amount, string Reason);

public sealed class ContributionGuidanceCalculator
{
    public static IReadOnlyDictionary<AssetClass, decimal> ClassBudgets(decimal amount, PortfolioHealthResult health, IReadOnlyList<GuidancePosition> positions)
    {
        var total = positions.Sum(p => p.CurrentValue) + amount;
        var required = health.AllocationDeviations.Any(d => d.Direction == AllocationDeviationDirection.Underweight);
        return health.AllocationDeviations.ToDictionary(d => d.AssetClass, d =>
        {
            if (!required) return amount;
            var gap = total * d.TargetPercentage / 100 - positions.Where(x => x.AssetClass == d.AssetClass).Sum(x => x.CurrentValue);
            // Even above target, a class can compete for its strategic share of new money.
            var strategicShare = amount * d.TargetPercentage / 100;
            // Round ceilings up individually. The optimizer reconciles the final cent across classes.
            return Math.Clamp(decimal.Ceiling(Math.Max(gap, strategicShare) * 100) / 100, 0, amount);
        });
    }

    public ContributionGuidance Calculate(ContributionGuidanceInput input, IReadOnlyList<ContributionCandidate>? context = null, ContributionPlanningContext? planning = null)
    {
        if (input.PortfolioId == Guid.Empty) throw new ArgumentException("A carteira é obrigatória.", nameof(input.PortfolioId));
        var amount = decimal.Round(input.ContributionAmount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(input.ContributionAmount));
        var positions = input.Positions.Where(p => p.CurrentValue >= 0).OrderBy(p => p.Ticker, StringComparer.Ordinal).ToArray();
        var budgets = ClassBudgets(amount, input.Health, positions);
        var active = input.Assessments.Where(a => a.Status != AssessmentStatus.Closed).ToLookup(a => a.AssetId);
        var candidates = context ?? positions.Select(p =>
        {
            var d = input.Health.AllocationDeviations.FirstOrDefault(x => x.AssetClass == p.AssetClass);
            var assessments = active[p.AssetId].Select(a => new ContributionAssessmentContext(a.AttentionPriority.ToString(),
                a.ActionRequirement.ToString(), a.Impact.ToString(), a.Summary, a.WhyItMatters, a.SuggestedBehavior, a.Confidence, [])).ToArray();
            return new ContributionCandidate(CandidateIdentity.Known(p.AssetId), p.Ticker, p.AssetClass, p.CurrentValue, p.CurrentWeight,
                d?.CurrentPercentage ?? 0, d?.TargetPercentage ?? 0, budgets.GetValueOrDefault(p.AssetClass),
                active[p.AssetId].Any(x => x.Impact == CapitalDecisionImpact.Block), assessments, p.AssetType, p.Sector,
                p.RecentContributionAmount, p.RecentContributionCount, p.LastContributionAt, p.SectorWeightWithinClass, p.HasPosition,
                p.AllocationNeedScore, p.DiversificationScore, p.UnderweightScore, p.RecentContributionPenalty, p.SectorCategory,
                p.GeographicExposureCoverage, p.GeographicExposures, p.EconomicCurrencyExposureCoverage, p.CurrencyExposures,
                p.ListingCountryCode, p.TradingCurrency, p.FinancialSnapshot)
            { FundType = p.FundType, UnderlyingSectorExposure = p.UnderlyingSectorExposure, IsEstablishingPosition = p.IsEstablishingPosition };
        }).ToArray();
        var decision = new PortfolioDecisionService().DecideDeterministically(amount, candidates, planning: planning);
        var selected = decision.RecommendedScenario?.Allocations.ToDictionary(x => x.Key, x => x.Amount) ?? [];
        var allocations = new List<ContributionAllocation>();
        var avoided = new List<AvoidedCandidate>();
        foreach (var candidate in candidates)
        {
            var id = candidate.AssetId;
            var evidence = active[id].Select(x => x.Evidence).OfType<string>().Distinct().ToArray();
            if (selected.TryGetValue(candidate.CandidateKey, out var value))
                allocations.Add(new(id, candidate.Ticker, candidate.AssetClass, value, AllocationReason(candidate, value), evidence));
            else if (candidate.HasBlock)
                avoided.Add(new(id, candidate.Ticker, candidate.AssetClass, ContributionAvoidanceReasonType.CapitalDecisionBlock,
                    "O Radar bloqueou o aumento de exposição neste ativo.", evidence));
            else if (candidate.ClassBudget <= 0)
                avoided.Add(new(id, candidate.Ticker, candidate.AssetClass, ContributionAvoidanceReasonType.ClassNotNeeded, ContributionText.ClassWithoutBudgetReason, []));
            else
                avoided.Add(new(id, candidate.Ticker, candidate.AssetClass, ContributionAvoidanceReasonType.LowerPriority,
                    candidate.RecentContributionCount > 0
                        ? $"O ativo recebeu {candidate.RecentContributionCount} aporte(s) recentemente e ficou fora da composição escolhida."
                        : "O ativo ficou fora da composição escolhida após comparar metas, concentração e limites disponíveis.", evidence));
        }
        var reasons = decision.Reasons.ToList();
        foreach (var d in input.Health.AllocationDeviations.Where(d => d.Direction == AllocationDeviationDirection.Underweight
                     && positions.All(x => x.AssetClass != d.AssetClass)))
            reasons.Add($"A classe {ContributionText.AssetClassLabel(d.AssetClass)} não possui ativo elegível cadastrado.");
        var status = positions.Length == 0 ? ContributionGuidanceStatus.EmptyPortfolio : budgets.Count == 0 ? ContributionGuidanceStatus.NoNeeds
            : allocations.Count == 0 ? ContributionGuidanceStatus.NoEligibleCandidates : ContributionGuidanceStatus.Calculated;
        var style = allocations.Count switch { 0 => ContributionAllocationStyle.NoAllocation, 1 => ContributionAllocationStyle.Concentrated, _ => ContributionAllocationStyle.Distributed };
        return new(status, input.PortfolioId, amount, allocations, avoided, amount - allocations.Sum(x => x.Amount), style, reasons,
            input.Assessments.Select(x => x.Evidence).OfType<string>().Distinct().ToArray(), input.Health.PolicyVersion,
            input.Assessments.Select(a => a.AssessmentVersion).Distinct().ToArray(), DateTimeOffset.UtcNow);
    }

    public static string AllocationReason(ContributionCandidate candidate, decimal amount)
    {
        var reason = $"{candidate.Ticker} foi selecionado na distribuição para {ContributionText.AssetClassLabel(candidate.AssetClass)}.";
        if (candidate.UnitPrice is > 0 and var price)
            reason += $" Estimativa de {amount / price:0} unidade(s) a R$ {price.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("pt-BR"))} pelo preço local.";
        if (ContributionOptimizer.RadarRisk(candidate) > 0) reason += " Há cautela ativa no Radar.";
        return reason;
    }
}
