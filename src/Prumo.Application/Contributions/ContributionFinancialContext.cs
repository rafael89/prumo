using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public static class ContributionFinancialContext
{
    private static bool Future(MetricEvidence m, DateTimeOffset asOf)
    {
        var today = DateOnly.FromDateTime(asOf.UtcDateTime);
        return m.ReferenceDate > today || m.ReferencePeriod > today || m.ObservedAt > asOf || m.ExtractedAt > asOf;
    }

    // Apply the same exclusions to local ranking and both AI passes.
    public static ContributionCandidate AsOf(ContributionCandidate candidate, DateTimeOffset at)
    {
        var today = DateOnly.FromDateTime(at.UtcDateTime);
        var intel = candidate.CandidateIntelligence;
        var invalid = intel?.MetricEvidence.Where(row => Status(row, intel, at) != "Available")
            .Select(row => row.Metric).ToHashSet() ?? [];
        var snapshot = candidate.FinancialSnapshot;
        if (snapshot?.ReferenceDate > today || snapshot?.ObservedAt > at) snapshot = null;
        if (snapshot != null && invalid.Count > 0)
            snapshot = snapshot with
            {
                NetIncome = invalid.Contains("NetIncome") ? null : snapshot.NetIncome,
                Equity = invalid.Contains("Equity") ? null : snapshot.Equity,
                TotalDebt = invalid.Contains("TotalDebt") ? null : snapshot.TotalDebt,
                Cash = invalid.Contains("Cash") ? null : snapshot.Cash,
                Roe = invalid.Contains("Roe") ? null : snapshot.Roe,
                PriceEarnings = invalid.Contains("PriceEarnings") ? null : snapshot.PriceEarnings,
                PriceBook = invalid.Contains("PriceBook") ? null : snapshot.PriceBook,
                EvEbitda = invalid.Contains("EvEbitda") ? null : snapshot.EvEbitda,
                DividendYield = invalid.Contains("DividendYield") ? null : snapshot.DividendYield,
                Revenue = invalid.Contains("Revenue") ? null : snapshot.Revenue,
                Ebitda = invalid.Contains("Ebitda") ? null : snapshot.Ebitda,
                Roic = invalid.Contains("Roic") ? null : snapshot.Roic,
                NetMargin = invalid.Contains("NetMargin") ? null : snapshot.NetMargin
            };
        if (intel?.History is { } history)
            intel = intel with { History = history with
            {
                Trends = history.Trends.Where(t => t.Date <= today && t.PreviousDate <= today && !invalid.Contains(t.Metric)).ToArray(),
                Multiples = history.Multiples.Where(m => !(m.Date > today || m.NavDate > today) && !invalid.Contains(m.Metric)
                    && !(m.Metric == "PriceBook" && invalid.Contains("NAVPerShare"))).ToArray(),
                Distributions = history.Distributions?.PriceDate > today ? null : history.Distributions
            }};
        if (intel != null)
            intel = intel with { Assessments = intel.Assessments.Where(a => !a.EvidenceReferences.Any(r => r.OccurredAt > at)).ToArray() };
        return candidate with { AnalysisAt = at, FinancialSnapshot = snapshot, CandidateIntelligence = intel,
            CurrentAssessments = intel?.Assessments ?? candidate.CurrentAssessments,
            MatchingCloseDate = candidate.MatchingCloseDate > today ? null : candidate.MatchingCloseDate };
    }

    internal static string Status(MetricEvidenceResolution row, CandidateIntelligence intelligence, DateTimeOffset asOf)
    {
        if (row.Status == MetricEvidenceResolutionStatus.Conflict) return "Conflict";
        if (row.Status != MetricEvidenceResolutionStatus.Resolved || row.Canonical is not { } m) return "Unavailable";
        if (Future(m, asOf)) return "Future";
        var state = intelligence.Freshness?.ByMetric.GetValueOrDefault(row.Metric, MetricApplicability.Unavailable);
        if (state != MetricApplicability.Available) return state?.ToString() ?? "Unavailable";
        return CandidateFreshnessPolicy.Evaluate(m.Metric, m.ReferenceDate, m.ReferencePeriod, m.PeriodType, m.ObservedAt, asOf).ToString();
    }

    // Only combine monetary observations with explicit, matching currencies and periods.
    internal static Dictionary<string, decimal> Derive(ContributionCandidate candidate, DateTimeOffset asOf)
    {
        var result = new Dictionary<string, decimal>();
        if (candidate.AssetType != AssetType.Stock || candidate.CandidateIntelligence is not { } intel) return result;
        var metrics = intel.MetricEvidence.Where(x => Status(x, intel, asOf) == "Available")
            .Select(x => x.Canonical!).Where(x => x.Unit == "currency" && !string.IsNullOrWhiteSpace(x.Currency)
                && x.ReferencePeriod != null && (x.ReferenceDate == null || x.ReferenceDate == x.ReferencePeriod))
            .ToDictionary(x => x.Metric);
        var earnings = metrics.GetValueOrDefault("NetIncome");
        var equity = metrics.GetValueOrDefault("Equity");
        var revenue = metrics.GetValueOrDefault("Revenue");
        var ebitda = metrics.GetValueOrDefault("Ebitda");
        var debt = metrics.GetValueOrDefault("TotalDebt");
        var cash = metrics.GetValueOrDefault("Cash");
        static bool Match(MetricEvidence a, MetricEvidence b) => a.Currency == b.Currency && a.ReferencePeriod == b.ReferencePeriod;
        static bool Year(MetricEvidence m) => m.PeriodType is FinancialPeriodType.Annual or FinancialPeriodType.Ttm;
        bool Missing(string metric) => !intel.MetricEvidence.Any(x => x.Metric == metric);
        if (earnings != null && Year(earnings) && equity is { Value: > 0, PeriodType: FinancialPeriodType.PointInTime }
            && Match(earnings, equity) && Missing("Roe"))
            result["returnOnClosingEquityPercent"] = decimal.Round(100m * earnings.Value / equity.Value, 2);

        if (candidate.SectorCategory == EconomicSector.Financials || candidate.Sector?.Trim().ToLowerInvariant() is "financials" or "financeiro" or "banks" or "bancos" or "seguros"
            || (candidate.SectorCategory is null && string.IsNullOrWhiteSpace(candidate.Sector))) return result;
        if (revenue is { Value: > 0, PeriodType: FinancialPeriodType.Annual or FinancialPeriodType.Ttm or FinancialPeriodType.Quarterly })
        {
            if (earnings != null && Match(earnings, revenue) && earnings.PeriodType == revenue.PeriodType && Missing("NetMargin"))
                result["netMarginPercent"] = decimal.Round(100m * earnings.Value / revenue.Value, 2);
            if (ebitda != null && Match(ebitda, revenue) && ebitda.PeriodType == revenue.PeriodType)
                result["ebitdaMarginPercent"] = decimal.Round(100m * ebitda.Value / revenue.Value, 2);
        }
        if (debt is { PeriodType: FinancialPeriodType.PointInTime } && cash is { PeriodType: FinancialPeriodType.PointInTime }
            && ebitda is { Value: > 0 } && Year(ebitda) && Match(debt, cash) && Match(debt, ebitda))
            result["netDebtToEbitda"] = decimal.Round((debt.Value - cash.Value) / ebitda.Value, 2);
        return result;
    }

    // A confidence label alone cannot establish a financial opportunity.
    public static string Conclusion(IReadOnlyList<ContributionCandidate> candidates,
        IReadOnlyList<CandidateAllocation> allocations, AllocationReview? acceptedReview, DateTimeOffset at)
    {
        if (allocations.Count == 0) return "Inconclusive";
        if (acceptedReview is not { Support.Count: > 0 } review || string.IsNullOrWhiteSpace(review.Reason))
            return "Allocation";
        var selected = candidates.Where(c => allocations.Any(a => a.Key == c.CandidateKey)).ToArray();
        if (selected.Length != allocations.Count) return "Allocation";
        var text = string.Join(" ", review.Considerations.Prepend(review.Reason));
        bool Mentioned(ContributionCandidate c) => System.Text.RegularExpressions.Regex.IsMatch(text,
            $@"\b{System.Text.RegularExpressions.Regex.Escape(c.Ticker)}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var alternatives = candidates.Where(c => c.EligibleForContribution && !selected.Contains(c)).ToArray();
        var otherClasses = alternatives.Where(c => selected.All(s => s.AssetClass != c.AssetClass)).ToArray();
        var comparable = otherClasses.Length > 0 ? otherClasses : alternatives;
        if (comparable.Length > 0 && !comparable.Any(Mentioned)) return "Allocation";
        if (!text.Contains("risco", StringComparison.OrdinalIgnoreCase) || !selected.All(Mentioned)) return "Allocation";

        var today = DateOnly.FromDateTime(at.UtcDateTime);
        if (review.Support.Any(f => f is null || !selected.Any(c => string.Equals(c.Ticker, f.Ticker, StringComparison.OrdinalIgnoreCase))))
            return "Allocation";
        bool Explains(params string[] terms) => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        foreach (var c in selected)
        {
            if (!c.EligibleForContribution || ContributionOptimizer.HasLiquidation(c) || c.UnitPrice is not > 0 || c.MatchingCloseDate is not { } close
                || close > today || close < today.AddDays(-35) || c.CandidateIntelligence is not { } intel)
                return "Allocation";
            var fundamental = false;
            var multiple = false;
            foreach (var fact in review.Support.Where(x => string.Equals(x.Ticker, c.Ticker, StringComparison.OrdinalIgnoreCase)))
            {
                var row = intel.MetricEvidence.FirstOrDefault(x => x.Metric == fact.Metric);
                if (row != null && Status(row, intel, at) != "Available") return "Allocation";
                var verified = row?.Canonical?.Value == fact.Value;
                if (fact.Metric is "PriceEarnings" or "PriceBook" or "EvEbitda")
                {
                    if (fact.Value <= 0 || (c.AssetType == AssetType.Fii && fact.Metric != "PriceBook")) return "Allocation";
                    var historical = intel.History?.Multiples.Any(x => x.Metric == fact.Metric && x.Value == fact.Value
                        && x.Date >= today.AddDays(-35) && x.Date <= today && !(x.NavDate > today)
                        && (x.Metric != "PriceBook" || !intel.MetricEvidence.Any(m => m.Metric == "NAVPerShare" && Status(m, intel, at) != "Available")));
                    if (!verified && historical != true) return "Allocation";
                    multiple |= fact.Metric switch
                    {
                        "PriceBook" => Explains("P/VP", "patrimonial"),
                        "PriceEarnings" => Explains("P/L", "preço sobre lucro"),
                        _ => Explains("EV/EBITDA")
                    };
                }
                else if (!verified) return "Allocation";
                else if (fact.Value > 0)
                    fundamental |= fact.Metric switch
                    {
                        "NetIncome" => Explains("lucro", "resultado líquido"),
                        "RecurringIncome" => Explains("recorrente"),
                        "DistributionCoverage" => Explains("cobertura"),
                        "Revenue" when c.AssetType == AssetType.Stock => Explains("receita"),
                        "Ebitda" when c.AssetType == AssetType.Stock => Explains("EBITDA"),
                        "Roe" when c.AssetType == AssetType.Stock => Explains("ROE", "retorno sobre o patrimônio"),
                        "Roic" when c.AssetType == AssetType.Stock => Explains("ROIC", "capital investido"),
                        "NetMargin" when c.AssetType == AssetType.Stock => Explains("margem"),
                        _ => false
                    };
            }
            if (!fundamental || !multiple) return "Allocation";
        }
        return "Grounded";
    }

    public static string[] Limitations(ContributionCandidate candidate, DateTimeOffset asOf)
    {
        var intel = candidate.CandidateIntelligence;
        var warnings = new List<string>();
        if (ContributionOptimizer.HasLiquidation(candidate)) warnings.Add("Há um evento de liquidação no Radar. Confira as condições antes de aportar.");
        if (candidate.AssetType is not (AssetType.Stock or AssetType.Fii or AssetType.Etf)) return [];
        if (candidate.UnitPrice is not > 0) warnings.Add("Sem preço local.");
        else if (candidate.MatchingCloseDate < DateOnly.FromDateTime(asOf.UtcDateTime).AddDays(-35)) warnings.Add("O fechamento local tem mais de 35 dias.");
        else if (candidate.MatchingCloseDate is null && candidate.ComparePrice() is null) warnings.Add("Data da cotação não confirmada.");
        var rows = intel?.MetricEvidence ?? [];
        if (rows.Any(x => x.Canonical is { } m && Future(m, asOf))) warnings.Add("Os indicadores derivados excluem dados com data futura.");
        if (rows.Any(x => x.Status == MetricEvidenceResolutionStatus.Conflict)) warnings.Add("Há divergências entre fontes financeiras.");
        if (!rows.Any(x => (x.Metric is "PriceEarnings" or "PriceBook" or "EvEbitda") && Status(x, intel!, asOf) == "Available")
            && intel?.History?.Multiples.Any(x => x.Date != null && x.Date <= DateOnly.FromDateTime(asOf.UtcDateTime)
                && x.Date >= DateOnly.FromDateTime(asOf.UtcDateTime).AddDays(-35)
                && !rows.Any(r => (r.Metric == x.Metric || (x.Metric == "PriceBook" && r.Metric == "NAVPerShare"))
                    && Status(r, intel!, asOf) != "Available")) != true)
            warnings.Add("Sem múltiplos recentes confirmados para avaliar o preço.");
        return warnings.ToArray();
    }

    public static IEnumerable<MetricEvidenceResolution> PromptMetrics(CandidateIntelligence intel, DateTimeOffset asOf, bool concise)
        => intel.MetricEvidence.Where(x => !concise || Status(x, intel, asOf) != "Available" ||
            x.Metric is "PriceEarnings" or "PriceBook" or "EvEbitda" or "DividendYield" or "Roe" or "Roic" or "NetMargin");

    internal static object Build(ContributionCandidate candidate, DateTimeOffset asOf, bool review, bool selected = false)
    {
        var intel = candidate.CandidateIntelligence;
        var rows = intel?.MetricEvidence ?? [];
        var history = intel?.History;
        var excluded = rows.Where(x => Status(x, intel!, asOf) != "Available").Select(x => x.Metric).ToHashSet();
        var concise = review && !selected;
        var metrics = (intel == null ? [] : PromptMetrics(intel, asOf, concise)).Select(x =>
        {
            var state = Status(x, intel!, asOf);
            var m = x.Canonical;
            if (state != "Available") return new object?[] { x.Metric, state };
            return new object?[] { x.Metric, m?.Value, m?.Unit, m?.Currency,
                m?.ReferencePeriod ?? m?.ReferenceDate, m?.PeriodType, state, m?.Confidence };
        });
        var conflicts = rows.Where(x => x.Status == MetricEvidenceResolutionStatus.Conflict).Select(x => new
        {
            x.Metric, conflict = true, alternativeEvidenceCount = x.Alternatives.Count,
            sources = x.Alternatives.Prepend(x.Canonical).Select(m => m?.SourceReference)
                .Where(s => !string.IsNullOrEmpty(s) && s.Length <= 48 && !s.Any(char.IsWhiteSpace)).Distinct().Take(2)
        });
        var context = new Dictionary<string, object?>
        {
            ["metrics"] = metrics,
            ["coverage"] = intel?.DimensionalCoverage.Where(x => x.Dimension is CandidateIntelligenceDimension.FinancialFundamental
                or CandidateIntelligenceDimension.Valuation or CandidateIntelligenceDimension.IncomeDistributions)
                .ToDictionary(x => x.Dimension.ToString(), x => x.Applicability)
        };
        if (!review && conflicts.Any()) context["conflicts"] = conflicts;
        var ratios = Derive(candidate, asOf);
        if (ratios.Count > 0) context["derived"] = ratios;
        var sources = rows.Where(x => x.Canonical?.SourceType is MetricEvidenceSourceType.ValuationSnapshot or MetricEvidenceSourceType.FundamentalSnapshot)
            .Select(x => x.Canonical!.SourceReference).Where(x => x != null).Distinct().ToArray();
        if (sources.Length > 0) context["snapshotSources"] = sources;
        if (history != null && (!concise || history.Multiples.Count > 0 || history.Trends.Any(x => x.Direction != 0)))
        {
            var today = DateOnly.FromDateTime(asOf.UtcDateTime);
            var trends = history.Trends.Where(x => !excluded.Contains(x.Metric) && x.Date <= today && (x.Direction != 0 || candidate.AssetType == AssetType.Stock))
                .Select(x => new object?[] { x.Metric, x.PreviousDate, x.Date, x.ChangePercent, x.Direction, x.Period }).ToArray();
            var multiples = history.Multiples.Where(x => !excluded.Contains(x.Metric) && (x.Date == null || x.Date <= today)
                && (x.Metric != "PriceBook" || !excluded.Contains("NAVPerShare")))
                .Select(x => new { x.Metric, x.Date, x.Value, x.HistoricalMedian, x.HistoricalMonths, x.PeerMedian, x.Peers, x.NavDate }).ToArray();
            if (trends.Length > 0 || multiples.Length > 0 || history.Distributions != null)
                context["localHistory"] = new { trends, multiples, history.Distributions };
        }
        return context;
    }
}
