using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public sealed record ContributionMonth(DateOnly Month, decimal Amount);
public sealed record ContributionPace(int ActiveMonths, decimal? MonthlyAmount);
public sealed record ContributionRetrospective(int Recommendations, int WithPurchases, int FullyExecuted,
    decimal Suggested, decimal Executed, int ComparableExecutions, decimal? AverageSuggestedGain,
    decimal? AverageExecutedGain, decimal? AverageLargestPositionGain, IReadOnlyList<RepeatedRecommendation> Frequent);
public sealed record RepeatedRecommendation(string Ticker, int Recommendations, int Purchases);
public sealed record PlanningClass(AssetClass AssetClass, decimal Target, decimal Value, bool Eligible, decimal? MinimumPrice);
public sealed record ContributionPlanningContext(DateOnly Month, ContributionPace Pace, ContributionRetrospective Memory,
    IReadOnlyList<PlanningClass> Classes);
public sealed record PlannedClassAmount(AssetClass AssetClass, decimal Amount);
public sealed record PlannedContribution(DateOnly Month, IReadOnlyList<PlannedClassAmount> Classes, decimal Unallocated, decimal Deviation);
public sealed record ContributionOutlook(decimal InitialDeviation, IReadOnlyList<PlannedContribution> Months);

public static class ContributionPlanning
{
    public static ContributionPace Estimate(DateOnly month, IEnumerable<ContributionMonth> purchases)
    {
        var totals = purchases.Where(x => x.Month >= month.AddMonths(-6) && x.Month < month && x.Amount > 0)
            .GroupBy(x => (x.Month.Year, x.Month.Month)).Select(g => g.Sum(x => x.Amount)).ToArray();
        return new(totals.Length, totals.Length < 3 ? null :
            decimal.Round(ContributionFinancialHistoryCalculator.Median(totals), 2, MidpointRounding.AwayFromZero));
    }

    // A class-level budget simulation, using today's prices, targets and eligibility.
    // Only the first contribution is an order-sized recommendation.
    public static ContributionOutlook Project(ContributionPlanningContext context, IReadOnlyList<PlannedClassAmount> current)
    {
        var classes = context.Classes.OrderBy(x => x.AssetClass).ToArray();
        var values = classes.Select(c => c.Value + current.Where(a => a.AssetClass == c.AssetClass).Sum(a => a.Amount)).ToArray();
        decimal Deviation()
        {
            var total = values.Sum();
            return decimal.Round(classes.Select((x, i) => Math.Abs((total > 0 ? values[i] / total * 100 : 0) - x.Target)).Sum(), 2);
        }
        var initial = Deviation();
        var months = new List<PlannedContribution>();
        if (context.Pace.MonthlyAmount is not > 0 || classes.Length == 0) return new(initial, months);
        var amount = context.Pace.MonthlyAmount.Value;
        for (var m = 1; m <= 6; m++)
        {
            var total = values.Sum() + amount;
            var limits = classes.Select((c, i) =>
            {
                var gap = Math.Max(0, total * c.Target / 100 - values[i]);
                var ceiling = c.Eligible ? Math.Min(amount, decimal.Ceiling(gap * 100) / 100) : 0;
                return new ContributionOptimizer.Limit(gap, ceiling);
            }).ToArray();
            var amounts = ContributionOptimizer.Distribute(amount, limits);
            var allocation = new List<PlannedClassAmount>();
            for (var i = 0; i < classes.Length; i++)
            {
                if (amounts[i] <= 0 || amounts[i] < classes[i].MinimumPrice) continue;
                values[i] += amounts[i];
                allocation.Add(new(classes[i].AssetClass, amounts[i]));
            }
            months.Add(new(context.Month.AddMonths(m), allocation, amount - allocation.Sum(a => a.Amount), Deviation()));
        }
        return new(initial, months);
    }
}
