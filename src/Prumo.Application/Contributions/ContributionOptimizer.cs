using Prumo.Application.Abstractions;
using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

/// <summary>
/// Compare gap correction with a diversified alternative using a bounded
/// set of baskets per class. The search is deterministic, not an exhaustive lot solver.
/// </summary>
internal static class ContributionOptimizer
{
    private const int ShortlistSize = 6;
    private const int BeamWidth = 4;

    internal sealed record Plan(IReadOnlyList<CandidateAllocation> Allocations, decimal Cost);
    internal sealed record Result(IReadOnlyList<Plan> Plans, int Evaluated);
    internal sealed record Limit(decimal Desired, decimal Ceiling);

    // Projection onto a capped simplex. All amounts are in reais. After solving for
    // the common offset, assign residual cents by marginal benefit in stable order.
    internal static decimal[] Distribute(decimal amount, Limit[] limits)
    {
        var target = Math.Min(amount, limits.Sum(x => x.Ceiling));
        if (target <= 0) return new decimal[limits.Length];
        var low = limits.Min(x => x.Desired - x.Ceiling);
        var high = limits.Max(x => x.Desired);
        decimal At(Limit x, decimal offset) => Math.Clamp(x.Desired - offset, 0, x.Ceiling);
        for (var i = 0; i < 96 && high - low > .0000001m; i++)
        {
            var mid = (low + high) / 2;
            if (limits.Sum(x => At(x, mid)) > target) low = mid;
            else high = mid;
        }
        var values = limits.Select(x => decimal.Floor(At(x, high) * 100) / 100).ToArray();
        var remainder = target - values.Sum();
        foreach (var i in Enumerable.Range(0, limits.Length).Where(i => values[i] < limits[i].Ceiling)
                     .OrderByDescending(i => limits[i].Desired - values[i]))
        {
            if (remainder < .01m) break;
            values[i] += .01m;
            remainder -= .01m;
        }
        return values;
    }

    public static Result Optimize(decimal amount, IReadOnlyList<ContributionCandidate> candidates,
        IReadOnlyList<CandidateFinancialEvaluation> financial, InvestorPolicy policy)
    {
        amount = decimal.Round(amount, 2);
        var total = candidates.Sum(x => x.CurrentValue);
        var classes = candidates.GroupBy(x => x.AssetClass).OrderBy(x => x.Key)
            .Select(g => new
            {
                // Retain the class share until Search can transfer budgets below the purchase minimum.
                Eligible = g.Where(x => x.EligibleForContribution && x.MinimumAllocation(amount) <= Math.Min(amount, x.ClassBudget)).ToArray(),
                Share = amount * g.First().TargetClassWeight / 100,
                Desired = (total + amount) * g.First().TargetClassWeight / 100 - g.Sum(x => x.CurrentValue),
                Ceiling = decimal.Floor(Math.Min(amount, g.First().ClassBudget) * 100) / 100
            })
            .Where(x => x.Eligible.Length > 0 && x.Ceiling > 0)
            .ToArray();
        var correction = Distribute(amount, classes.Select(x => new Limit(x.Desired,
            Math.Clamp(decimal.Ceiling(x.Desired * 100) / 100, 0, x.Ceiling))).ToArray());
        var evaluations = financial.ToDictionary(x => x.AssetId);
        var exposure = PortfolioExposureAggregator.Aggregate(candidates);
        var byKey = candidates.ToDictionary(x => x.CandidateKey);
        var held = candidates.Where(x => x.CurrentValue > 0).ToArray();
        var risks = candidates.ToDictionary(c => c.CandidateKey, RadarRisk);
        var evaluated = 0;
        // Compare individual classes independently of target gaps. Correction is one alternative.
        var plans = Search(correction.ToArray()).AsEnumerable();
        for (var i = 0; i < classes.Length; i++)
        {
            var individual = new decimal[classes.Length];
            individual[i] = classes[i].Ceiling;
            if (!individual.SequenceEqual(correction)) plans = plans.Concat(Search(individual));
        }
        if (correction.Contains(0m) && correction.Sum() > 0)
        {
            // Compare a midpoint between correction and strategic weights. Keep
            // the same investable total so blocked needs don't fund other classes.
            var mixed = Distribute(correction.Sum(), classes.Select((x, i) =>
                new Limit((correction[i] + x.Share) / 2, x.Ceiling)).ToArray());
            if (!mixed.SequenceEqual(correction))
                plans = plans.Concat(Search(mixed));
        }
        var ranked = plans.DistinctBy(p => string.Join("|", p.Allocations.Select(a => $"{a.Key.Value}={a.Amount:F2}")))
            .OrderBy(p => p.Cost)
            .ThenBy(p => ContributionProjectionEvaluator.AggregateClassDeviation(candidates, p.Allocations))
            .Take(BeamWidth).ToArray();
        return new(ranked, evaluated);

        Plan[] Search(decimal[] budgets)
        {
            var ceilings = classes.Select((x, i) => budgets[i] > 0 ? x.Ceiling : 0m).ToArray();
            // With small contributions an ideal fractional class share can be below
            // every available unit. Transfer only unusable shares, within the ceilings.
            var spare = 0m;
            for (var i = 0; i < classes.Length; i++)
            {
                var cheapest = classes[i].Eligible.Min(x => x.MinimumAllocation(amount));
                if (budgets[i] >= cheapest) continue;
                spare += budgets[i];
                budgets[i] = 0;
            }
            foreach (var i in Enumerable.Range(0, classes.Length).OrderByDescending(i => classes[i].Desired - budgets[i]))
            {
                if (spare == 0) break;
                var extra = Math.Min(spare, ceilings[i] - budgets[i]);
                if (budgets[i] + extra < classes[i].Eligible.Min(x => x.MinimumAllocation(amount))) continue;
                budgets[i] += extra;
                spare -= extra;
            }
            Plan[] beam = [new([], 0)];
            var intended = 0m;
            for (var i = 0; i < classes.Length; i++)
            {
                var budget = budgets[i];
                if (budget <= 0) continue;
                var eligible = classes[i].Eligible.Where(x => x.MinimumAllocation(amount) <= budget)
                    .OrderBy(c => risks[c.CandidateKey]).ThenByDescending(x => x.DecisionScore + (x.CandidateIntelligence?.History?.Adjustment ?? 0))
                    .ThenByDescending(x => policy.PreferExistingPositionsWhenEquivalent && x.HasPosition)
                    .ThenBy(x => x.CurrentValue).ThenBy(x => x.Ticker, StringComparer.Ordinal)
                    .ThenBy(x => x.CandidateKey.Value, StringComparer.Ordinal).ToArray();
                var shortlist = eligible.Take(ShortlistSize).ToArray();
                if (shortlist.Length == 0) continue;
                intended += budget;
                var baskets = Baskets(shortlist, budget, total, amount)
                    .Concat(eligible.Skip(ShortlistSize).Select(c => RoundLots([c], [budget], budget)))
                    .Where(items => items.Length > 0 && items.All(item => item.Amount >= byKey[item.Key].MinimumAllocation(amount)))
                    .DistinctBy(items => string.Join("|", items.Select(a => $"{a.Key.Value}={a.Amount:F2}"))).ToArray();
                var expanded = new List<Plan>();
                foreach (var prior in beam)
                foreach (var basket in baskets)
                {
                    CandidateAllocation[] items = [..prior.Allocations, ..basket];
                    var cost = Cost(items, byKey, evaluations, exposure, held, total + amount, risks);
                    // A cent left over must not outweigh a material increase in concentration.
                    var unspentShare = (intended - items.Sum(x => x.Amount)) / intended;
                    expanded.Add(new(items, cost + 100m * unspentShare));
                    evaluated++;
                }
                if (expanded.Count > 0)
                    beam = expanded.OrderBy(x => x.Cost).ThenByDescending(x => x.Allocations.Sum(a => a.Amount)).ThenBy(x => x.Allocations.Count).Take(BeamWidth).ToArray();
            }
            return beam.Where(x => x.Allocations.Count > 0).ToArray();
        }
    }

    private static IEnumerable<CandidateAllocation[]> Baskets(ContributionCandidate[] assets, decimal budget, decimal total, decimal amount)
    {
        for (var i = 0; i < assets.Length; i++)
        {
            var a = assets[i];
            yield return RoundLots([a], [budget], budget);
            if (total == 0) continue;
            for (var j = i + 1; j < assets.Length; j++)
            {
                var b = assets[j];
                yield return Level([a, b], budget);
                // Solve the two-position quadratic including the marginal score.
                var adjusted = (budget + b.CurrentValue - a.CurrentValue) / 2
                    + (a.DecisionScore - b.DecisionScore) * (total + amount) / 800;
                adjusted = decimal.Round(Math.Clamp(adjusted, 0, budget), 2);
                yield return RoundLots([a, b], [adjusted, budget - adjusted], budget);
                for (var step = 1; step < 10; step++)
                {
                    var left = decimal.Round(budget * step / 10, 2);
                    yield return RoundLots([a, b], [left, budget - left], budget);
                }
                for (var k = j + 1; k < assets.Length; k++)
                {
                    var c = assets[k];
                    yield return Level([a, b, c], budget);
                    var third = decimal.Floor(budget * 100 / 3) / 100;
                    yield return RoundLots([a, b, c], [third, third, budget - 2 * third], budget);
                }
            }
        }
    }

    private static CandidateAllocation[] Level(ContributionCandidate[] assets, decimal budget)
        => RoundLots(assets, Distribute(budget, assets.Select(x => new Limit(-x.CurrentValue, budget)).ToArray()), budget);

    private static CandidateAllocation[] RoundLots(ContributionCandidate[] assets, decimal[] amounts, decimal budget)
    {
        var units = assets.Select(x => x.UnitPrice is > 0 ? x.UnitPrice.Value : .01m).ToArray();
        for (var i = 0; i < assets.Length; i++) amounts[i] -= amounts[i] % units[i];
        var remaining = budget - amounts.Sum();
        foreach (var i in Enumerable.Range(0, assets.Length).OrderBy(i => remaining % units[i]))
        {
            var extra = remaining - remaining % units[i];
            amounts[i] += extra;
            remaining -= extra;
        }
        return assets.Select((a, i) => new CandidateAllocation(a.Identity, amounts[i])).Where(x => x.Amount > 0).ToArray();
    }

    internal static bool HasLiquidation(ContributionCandidate candidate) =>
        candidate.CandidateIntelligence is { } intel && intel.RecentEvents.Any(e => e.Type == InvestmentEventType.Liquidation)
        && ContributionEventContext.SelectForPrompt(intel, candidate.AnalysisAt ?? DateTimeOffset.UtcNow)
            .Any(e => e.Type == InvestmentEventType.Liquidation);

    internal static int RadarRisk(ContributionCandidate candidate)
        => HasLiquidation(candidate) || candidate.CurrentAssessments.Any(x => x.CapitalDecisionImpact == "Caution") ? 1
            : candidate.CurrentAssessments.Any(x => x.CapitalDecisionImpact == "Favor") ? -1 : 0;

    internal static bool CanUseIncome(ContributionCandidate c)
        => c.CandidateIntelligence?.Freshness?.ByMetric.GetValueOrDefault("NetIncome") is not MetricApplicability.Stale
            && c.CandidateIntelligence?.MetricEvidence.Any(x => x.Metric == "NetIncome" && x.Status == MetricEvidenceResolutionStatus.Conflict) != true;

    // Cost in percentage points, weighted by money rather than number of tickers.
    // Incremental sum of squared weights (HHI) rewards diversification. Compare
    // exposures only when both states have complete coverage.
    private static decimal Cost(CandidateAllocation[] items, Dictionary<CandidateKey, ContributionCandidate> byKey,
        Dictionary<Guid, CandidateFinancialEvaluation> financial, PortfolioExposureSummary before,
        ContributionCandidate[] held, decimal projected, Dictionary<CandidateKey, int> risks)
    {
        var spent = items.Sum(x => x.Amount);
        var cost = .25m * (items.Length - 1);
        foreach (var item in items)
        {
            var c = byKey[item.Key];
            var quality = c.Identity.AssetId is Guid id && CanUseIncome(c) ? financial.GetValueOrDefault(id)?.Quality : null;
            var qualityPenalty = quality is { Freshness: FinancialEvidenceFreshness.Fresh, Category: "Weak" } ? 3m
                : quality is { Freshness: FinancialEvidenceFreshness.Fresh, Category: "Acceptable" } ? -1m : 0;
            var positionCost = (2 * c.CurrentValue + item.Amount) / projected * 100;
            cost += item.Amount / spent * (positionCost + 25 * risks[c.CandidateKey] - c.DecisionScore / 2
                + qualityPenalty - (c.CandidateIntelligence?.History?.Adjustment ?? 0));
        }
        if (before.Sector.Coverage == ExposureCoverage.Complete || before.Geography.Coverage == ExposureCoverage.Complete
            || before.Currency.Coverage == ExposureCoverage.Complete)
        {
            var universe = held.Concat(items.Select(a => byKey[a.Key]).Where(x => x.CurrentValue == 0)).ToArray();
            var after = PortfolioExposureAggregator.Aggregate(universe, items);
            cost += ExposureChange(before.Sector, after.Sector) + ExposureChange(before.Geography, after.Geography)
                + ExposureChange(before.Currency, after.Currency);
        }
        return cost;
    }

    private static decimal ExposureChange(PortfolioExposureDimensionSummary before, PortfolioExposureDimensionSummary after)
    {
        static decimal Concentration(PortfolioExposureDimensionSummary d) => d.Buckets.Sum(x => x.PortfolioPercentage * x.PortfolioPercentage) / 100;
        return before.Coverage == ExposureCoverage.Complete && after.Coverage == ExposureCoverage.Complete
            ? (Concentration(after) - Concentration(before)) / 2 : 0;
    }
}
