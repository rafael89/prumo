using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public sealed record ContributionQualityCheck(bool Accepted, string Code, string Explanation,
    decimal DeviationDifference, decimal LargestPositionDifference, IReadOnlyList<string> Warnings);

/// <summary>Compare feasible compositions using local data only. Deltas are percentage points.</summary>
public static class ContributionQualityValidator
{
    public const string Version = "local-composition-v10";
    private const decimal MaterialGap = 2m;
    private const decimal Noise = .01m;

    public static ContributionQualityCheck Evaluate(IReadOnlyList<ContributionCandidate> candidates,
        IReadOnlyList<CandidateAllocation> reference, IReadOnlyList<CandidateAllocation> proposed, string? rationale = null)
    {
        var byKey = candidates.ToDictionary(c => c.CandidateKey);
        var warnings = new List<string>();
        foreach (var item in proposed)
        {
            var c = byKey[item.Key];
            if (c.UnitPrice is null && c.AssetType is AssetType.Stock or AssetType.Etf or AssetType.Fii)
                warnings.Add($"{c.Ticker} sem preço local para conferir a quantidade.");
            if (c.CandidateIntelligence?.Freshness?.ByMetric.Values.Contains(MetricApplicability.Stale) == true)
                warnings.Add($"{c.Ticker} possui indicadores desatualizados.");
            if (c.CandidateIntelligence?.History?.TrendSignal < 0)
                warnings.Add($"{c.Ticker} apresentou deterioração em múltiplos indicadores comparáveis.");
            if (c.CandidateIntelligence?.MetricEvidence.Any(x => x.Status == MetricEvidenceResolutionStatus.Conflict) == true)
                warnings.Add($"{c.Ticker} possui indicadores conflitantes.");
        }
        // An explicit decision to wait must not be converted into a purchase.
        if (proposed.Count == 0)
            return new(true, "no-action", "Sem comparação entre compras.", 0, 0, warnings);

        var baseline = reference.Count == 0 ? null : CompositionProjectionEvaluator.Project(candidates, reference);
        var proposal = CompositionProjectionEvaluator.Project(candidates, proposed);
        var gap = proposal.Impact.ClassDeviationAfter - (baseline?.Impact.ClassDeviationAfter ?? proposal.Impact.ClassDeviationBefore);
        var largest = proposal.Impact.LargestPositionWeightAfter - (baseline?.Impact.LargestPositionWeightAfter ?? proposal.Impact.LargestPositionWeightBefore);
        ContributionQualityCheck Reject(string code, string reason) => new(false, code, reason, gap, largest, warnings);

        if (rationale is not null)
        {
            // Only check explicit claims that can be contradicted by the projection.
            var text = rationale.ToLowerInvariant();
            if ((text.Contains("reduz o desvio") || text.Contains("diminui o desvio")) && proposal.Impact.ClassDeviationGain < -Noise
                || (text.Contains("reduz o peso da maior posição") || text.Contains("dilui a maior posição")) && proposal.Impact.LargestPositionWeightGain < -Noise)
                return Reject("contradictory-reason", "A justificativa afirma uma redução que contradiz a projeção da carteira.");
        }

        // Independent AI proposals are checked against the current holdings, without a target purchase.
        if (baseline is null)
        {
            if (gap > MaterialGap) warnings.Add($"O desvio agregado das metas aumenta em {gap:0.##} p.p.");
            if (largest > MaterialGap && proposal.Impact.LargestPositionWeightAfter >= 20m)
                warnings.Add($"A maior posição passa a representar {proposal.Impact.LargestPositionWeightAfter:0.##}% da carteira.");
            return new(true, "accepted", "Impacto conferido em relação à carteira atual.", gap, largest, warnings);
        }
        if (gap > MaterialGap)
            warnings.Add($"O desvio das classes supera o cenário de referência em {gap:0.##} p.p.");
        if (largest > MaterialGap && proposal.Impact.LargestPositionWeightAfter >= 20m && gap >= -Noise)
            return Reject("concentration", $"A maior posição supera a referência em {largest:0.##} p.p. sem corrigir o desvio.");

        decimal Share(IReadOnlyList<CandidateAllocation> items, Func<ContributionCandidate, bool> matches) => items
            .Where(a => matches(byKey[a.Key])).Sum(a => a.Amount) / items.Sum(a => a.Amount);
        static bool Caution(ContributionCandidate c) => ContributionOptimizer.RadarRisk(c) > 0;
        static bool Weak(ContributionCandidate c) => c.CandidateIntelligence?.History?.TrendSignal < 0 || c.Identity.AssetId is Guid id
            && ContributionOptimizer.CanUseIncome(c)
            && CandidateFinancialEvaluator.Evaluate(id, c.AssetType, c.FinancialSnapshot, c.AnalysisAt).Quality
                is { Category: "Weak", Freshness: FinancialEvidenceFreshness.Fresh };
        // All differences are in percentage points. Small gains can justify a
        // trade-off, but a loss alone must be material to veto the proposal.
        var local = baseline.PortfolioAfter;
        var ai = proposal.PortfolioAfter;
        (string Metric, decimal Difference)[] differences =
        [
            ("O peso da maior posição", largest),
            ("A parcela do aporte em ativos com cautela", 100m * (Share(proposed, Caution) - Share(reference, Caution))),
            ("A parcela do aporte em ativos com fundamentos fracos ou em deterioração", 100m * (Share(proposed, Weak) - Share(reference, Weak))),
            ("A maior exposição setorial", ExposureDifference(local.Sector, ai.Sector)),
            ("A maior exposição geográfica", ExposureDifference(local.Geography, ai.Geography)),
            ("A maior exposição cambial", ExposureDifference(local.Currency, ai.Currency))
        ];
        if (gap >= -Noise && differences.All(d => d.Difference >= -Noise)
            && proposed.Sum(x => x.Amount) <= reference.Sum(x => x.Amount))
        {
            var loss = differences.MaxBy(d => d.Difference);
            if (loss.Difference > MaterialGap)
                return Reject("dominated", $"{loss.Metric} supera a referência em {loss.Difference:0.##} p.p. sem ganho nas demais dimensões comparáveis.");
        }

        return new(true, "accepted", "Composição aprovada na comparação local.", gap, largest, warnings);
    }

    private static decimal ExposureDifference(PortfolioExposureDimensionSummary reference, PortfolioExposureDimensionSummary proposal)
        => reference.Coverage == ExposureCoverage.Complete && proposal.Coverage == ExposureCoverage.Complete
            ? proposal.Buckets.Max(x => x.PortfolioPercentage) - reference.Buckets.Max(x => x.PortfolioPercentage)
            : 0m;
}

public sealed class ContributionQualityException(ContributionQualityCheck check)
    : InvalidOperationException($"A IA propôs uma composição inferior. {check.Explanation}")
{
    public ContributionQualityCheck Check { get; } = check;
}
