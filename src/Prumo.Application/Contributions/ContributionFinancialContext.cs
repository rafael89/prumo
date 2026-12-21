using System.Text.RegularExpressions;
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
        // Archived jobs predate the semantic projection. Rebuild from the saved excerpts only.
        var original = intel?.MetricEvidence ?? [];
        if (intel != null && original.Any(r => r.Canonical is { SourceType: MetricEvidenceSourceType.Document, OriginalMetric: null }
            || r.Alternatives.Any(a => a.SourceType == MetricEvidenceSourceType.Document && a.OriginalMetric == null)))
        {
            var facts = original.SelectMany(r => r.Canonical == null ? r.Alternatives : r.Alternatives.Prepend(r.Canonical));
            var recovered = MetricEvidenceResolver.ResolveFacts(candidate.Ticker, facts);
            var states = recovered.Metrics.ToDictionary(r => r.Metric, r => r.Canonical is { } m
                ? CandidateFreshnessPolicy.Evaluate(m.Metric, m.ReferenceDate, m.ReferencePeriod, m.PeriodType, m.ObservedAt, at)
                : MetricApplicability.Unavailable);
            intel = intel with { MetricEvidence = recovered.Metrics,
                Freshness = new(CandidateFreshnessPolicy.Version, states, intel.Freshness?.ByDimension ??
                    new Dictionary<CandidateIntelligenceDimension, MetricApplicability>()) };
        }
        var invalid = intel?.MetricEvidence.Where(row => Status(row, intel, at) != "Available")
            .Select(row => row.Metric).ToHashSet() ?? [];
        foreach (var prior in original)
            if (intel?.MetricEvidence.Any(r => r.Metric == prior.Metric && r.Canonical?.Value == prior.Canonical?.Value) != true)
                invalid.Add(prior.Metric);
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
                Distributions = history.Distributions?.PriceDate > today || history.Distributions?.Last > today ? null : history.Distributions,
                OtherDistributions = history.OtherDistributions.Where(d => !(d.PriceDate > today || d.Last > today)).ToArray()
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

    // Only exempt the specific claim qualified by uncertainty. A caveat elsewhere
    // in the same sentence must not authorize a separate price or income claim.
    private const string Claim =
        @"(?:barat[oa]s?|car[oa]s?|(?:sub|sobre|super)avaliad\w*|descontos?|pechincha|preço justo|potencial de alta|" +
        @"garantid\w*|garante|valorização certa|atrativ\w*|atraentes?|oportunidade de compra|" +
        @"vantagem (?:financeira de compra|de preço)|(?:in)?sustentáve(?:l|is)|sustentabilidade)";
    private const string Uncertain =
        @"(?:não (?:comprova|demonstra|confirma|prova|garante|permite|é possível|foi possível|se pode|podemos|há como)|" +
        @"impede|impedindo|incerteza sobre|insuficientes? para|faltam dados para|" +
        @"(?:sem|não há) (?:dados|base|evidências?|comprovação|confirmação|garantia)(?: suficientes?)? (?:de|para))";
    private const string Assessment = @"(?:afirmar|demonstrar|comprovar|avaliar|confirmar|concluir|inferir|determinar|atestar|garantir|sustentar)";
    private const string Subject =
        @"(?: que| se)?(?: (?:a|o|um|uma))?(?: (?:preço|renda|retorno|ação|fundo|ativo|papel|compra|cotação|[a-z]{4}\d{1,2}))?" +
        @"(?: (?:é|está|seja|esteja|ser|estar|há))?";
    private const string QualifiedClaim = Subject + " " + Claim + @"\b(?: (?:de preço|do preço|da renda|dos dividendos))?";
    private const string Verified = @"(?:comprovad[ao]|confirmad[ao]|demonstrad[ao])";

    private static bool HasUnsupportedClaim(string sentence)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (!Regex.IsMatch(sentence, $@"\b{Claim}\b", options)) return false;
        var remaining = Regex.Replace(sentence,
            $@"\b(?:{Uncertain}(?: {Assessment})?|sem {Assessment}){QualifiedClaim}(?:(?: ou| nem){QualifiedClaim})*", "", options);
        // "Não há desconto comprovado" describes missing proof. "Não há desconto" asserts a price judgment.
        remaining = Regex.Replace(remaining,
            $@"\b(?:não há|não|sem)(?: uma?)? {Claim} {Verified}\b", "", options);
        remaining = Regex.Replace(remaining, @"\bnão garante\b", "", options);
        remaining = Regex.Replace(remaining,
            $@"\b{Claim}\b(?: (?:do preço|da renda|dos dividendos))? (?:não (?:foi |está |é |pôde ser )?{Verified}|(?:permanece|é|segue) incert[ao])\b", "", options);
        return Regex.IsMatch(remaining, $@"\b{Claim}\b", options);
    }

    public static string QualitativeComparison(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        // A rejected sentence must not take a paragraph break or an adjacent caveat with it.
        var normalized = Regex.Replace(text.Trim(),
            @"(?i)\bsem resultado recorrente\b(?! (?:informado|confirmado|documentado))", "sem resultado recorrente documentado");
        var lines = normalized.ReplaceLineEndings("\n").Split('\n').Select(line =>
            string.Concat(Regex.Split(line, @"(?<=[.!?])(?=\s+)")
                .Where(sentence => !HasUnsupportedClaim(sentence.TrimStart()))).Trim());
        return Regex.Replace(string.Join("\n", lines).Trim(), @"\n{3,}", "\n\n");
    }

    // Only describe the validated composition. Never redistribute its remaining cash.
    public static string? BalanceReason(decimal budget, IReadOnlyList<ContributionCandidate> candidates,
        AllocationProposal proposal, AllocationReview? review, AllocationReviewResolution resolution)
    {
        var allocations = resolution.FinalAllocations;
        var balance = budget - allocations.Sum(a => a.Amount);
        if (balance <= 0) return null;
        if (allocations.Count == 0)
        {
            var eligible = candidates.Where(c => c.EligibleForContribution).ToArray();
            return eligible.Length > 0 && eligible.All(c => c.MinimumAllocation(budget) > Math.Min(budget, c.ClassBudget))
                ? "FinancialConstraint" : "NoAction";
        }

        var reserve = resolution.ReviewAccepted ? review?.PreserveCapital : proposal.PreserveCapital;
        if (resolution.Outcome == "confirm") reserve ??= proposal.PreserveCapital;
        if (reserve == true) return "StrategicReserve";

        var amounts = allocations.ToDictionary(a => a.Key, a => a.Amount);
        var selected = candidates.Where(c => amounts.ContainsKey(c.CandidateKey)).ToArray();
        if (selected.Length != allocations.Count || selected.Any(c => c.UnitPrice is not > 0)) return null;
        var affordable = selected.Where(c => c.UnitPrice <= balance).ToArray();
        if (affordable.Length == 0) return "WholeUnits";
        var spent = selected.GroupBy(c => c.AssetClass).ToDictionary(g => g.Key,
            g => g.Sum(c => amounts[c.CandidateKey]));
        return affordable.All(c => spent[c.AssetClass] + c.UnitPrice > c.ClassBudget) ? "FinancialConstraint" : null;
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
        bool Mentioned(ContributionCandidate c) => Regex.IsMatch(text,
            $@"\b{Regex.Escape(c.Ticker)}\b", RegexOptions.IgnoreCase);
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
                        "NetIncome.Recurring" => Explains("lucro recorrente", "resultado recorrente"),
                        "NetIncome.Consolidated" => Explains("lucro consolidado", "resultado consolidado"),
                        "NetIncome.Adjusted" => Explains("lucro ajustado", "resultado ajustado"),
                        "Ebitda.Adjusted" when c.AssetType == AssetType.Stock => Explains("EBITDA ajustado"),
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
        if (rows.Any(x => x.Status == MetricEvidenceResolutionStatus.Unavailable && x.ConflictReason != null))
            warnings.Add("Há evidências sem identificação financeira segura, excluídas dos cálculos.");
        if (rows.Any(x => x.Status == MetricEvidenceResolutionStatus.Conflict)) warnings.Add("Há divergências entre fontes financeiras.");
        if (!rows.Any(x => (x.Metric is "PriceEarnings" or "PriceBook" or "EvEbitda") && Status(x, intel!, asOf) == "Available")
            && intel?.History?.Multiples.Any(x => x.Date != null && x.Date <= DateOnly.FromDateTime(asOf.UtcDateTime)
                && x.Date >= DateOnly.FromDateTime(asOf.UtcDateTime).AddDays(-35)
                && !rows.Any(r => (r.Metric == x.Metric || (x.Metric == "PriceBook" && r.Metric == "NAVPerShare"))
                    && Status(r, intel!, asOf) != "Available")) != true)
            warnings.Add("Sem múltiplos recentes confirmados para avaliar o preço.");
        return warnings.ToArray();
    }

    internal static object Build(ContributionCandidate candidate, DateTimeOffset asOf, bool review)
    {
        var intel = candidate.CandidateIntelligence;
        var rows = intel?.MetricEvidence ?? [];
        var history = intel?.History;
        var today = DateOnly.FromDateTime(asOf.UtcDateTime);
        var payments = (intel?.DocumentedPayments ?? history?.Payments() ?? [])
            .Where(d => !(d.Last > today || d.PriceDate > today)).ToArray();
        var excluded = rows.Where(x => Status(x, intel!, asOf) != "Available").Select(x => x.Metric).ToHashSet();
        var metrics = rows.Select(x =>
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
            ["coverage"] = new[] { CandidateIntelligenceDimension.FinancialFundamental, CandidateIntelligenceDimension.Valuation,
                CandidateIntelligenceDimension.IncomeDistributions }.ToDictionary(d => d.ToString(), d =>
            {
                var status = MetricApplicabilityResolver.Dimension(d, candidate.AssetType, candidate.FundType, new(rows), asOf).Applicability;
                if (d == CandidateIntelligenceDimension.IncomeDistributions && payments.Length > 0)
                    return payments.Any(d => d.Months == 12 && !d.Extraordinary) ? MetricApplicability.Available : MetricApplicability.Partial;
                if (d == CandidateIntelligenceDimension.Valuation && history?.Multiples.Count > 0 && status != MetricApplicability.Available)
                    return MetricApplicability.Partial;
                return status;
            })
        };
        if (!review && conflicts.Any()) context["conflicts"] = conflicts;
        var ratios = Derive(candidate, asOf);
        if (ratios.Count > 0) context["derived"] = ratios;
        var sources = rows.Where(x => x.Canonical?.SourceType is MetricEvidenceSourceType.ValuationSnapshot or MetricEvidenceSourceType.FundamentalSnapshot)
            .Select(x => x.Canonical!.SourceReference).Where(x => x != null).Distinct().ToArray();
        if (sources.Length > 0) context["snapshotSources"] = sources;
        if (history != null)
        {
            var qualified = (intel?.QualifiedTrends ?? []).Where(t => rows.Any(r => r.Metric == t.Metric
                && r.Canonical is { } m && m.ReferencePeriod == t.Date && m.Value == t.Current
                && m.Unit == t.Unit && m.Currency == t.Currency && m.PeriodType?.ToString() == t.Period));
            var trends = history.Trends.Concat(qualified)
                .Where(x => !excluded.Contains(x.Metric) && x.Date <= today && x.PreviousDate < x.Date
                    && (x.Direction != 0 || candidate.AssetType == AssetType.Stock))
                .Select(x => new object?[] { x.Metric, x.PreviousDate, x.Date, x.ChangePercent, x.Period,
                    x.Previous, x.Current, x.Unit, x.Currency }).ToArray();
            var multiples = history.Multiples.Where(x => !excluded.Contains(x.Metric) && (x.Date == null || x.Date <= today)
                && (x.Metric != "PriceBook" || !excluded.Contains("NAVPerShare")))
                .Select(x => new { x.Metric, x.Date, x.Value, x.HistoricalMedian, x.HistoricalMonths, x.PeerMedian, x.Peers, x.NavDate }).ToArray();
            var income = payments.Select(d => candidate.MatchingCloseDate == null && d.Payments == 0
                    ? d.WithIndicativePrice(candidate.UnitPrice) : d)
                .Select(d => d.Payments == 0 ? (object)new { d.Kind, d.Months, d.AnnualPerShare, d.YieldPercent, d.PriceDate, d.ReferencePrice, d.IndicativeYieldPercent }
                    : new { d.Kind, d.Basis, d.Extraordinary, d.Months, d.First, d.Last,
                    d.Payments, d.ObservedPerShare, d.AnnualPerShare,
                    d.Mean, d.Median, d.LastVsFirstPercent, d.YieldPercent, d.PriceDate, d.ReferencePrice, d.IndicativeYieldPercent }).ToArray();
            if (trends.Length > 0 || multiples.Length > 0 || income.Length > 0)
                context["localHistory"] = new { trends, multiples, distributions = income };
        }
        return context;
    }
}
