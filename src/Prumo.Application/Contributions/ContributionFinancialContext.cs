using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public static class ContributionFinancialContext
{
    private static bool Future(MetricEvidence m, DateTimeOffset asOf)
    {
        var today = DateOnly.FromDateTime(asOf.UtcDateTime);
        return m.ReferenceDate > today || m.ReferencePeriod > today || m.ObservedAt > asOf || m.ExtractedAt > asOf;
    }

    private static string Status(MetricEvidenceResolution row, CandidateIntelligence intelligence, DateTimeOffset asOf)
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

    public static string[] Limitations(ContributionCandidate candidate, DateTimeOffset asOf)
    {
        var intel = candidate.CandidateIntelligence;
        var warnings = new List<string>();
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
