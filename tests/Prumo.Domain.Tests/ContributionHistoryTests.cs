using System.Text.Json;
using Prumo.Application.Contributions;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class ContributionHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 9, 1);

    private static FinancialObservation Point(string name, decimal value, int months = 0)
        => new(name, Date.AddMonths(months), value, FinancialPeriodType.PointInTime, "value", "BRL",
            Now.AddMonths(months).AddDays(-10), "test");

    [Fact]
    public void Trends_use_like_periods_ignore_future_conflicts_stale_and_zero_bases()
    {
        var result = ContributionFinancialHistoryCalculator.Calculate(AssetType.Stock, [
            Point("Revenue", 100, -12), Point("Revenue", 110), Point("Revenue", 1000, 1),
            Point("Revenue", 123) with { KnownAt = Now.AddDays(1) },
            Point("Equity", 10, -12), Point("Equity", 13) with { Currency = "USD" },
            Point("Cash", 0, -12), Point("Cash", 20),
            Point("NetIncome", 10, -12), Point("NetIncome", 12), Point("NetIncome", 13),
            Point("Ebitda", 10, -12), Point("Ebitda", 20) with { Period = FinancialPeriodType.Quarterly },
            Point("TotalDebt", 100, -12), Point("TotalDebt", 80),
            Point("Roe", 10, -26), Point("Roe", 20, -14),
            Point("Roic", 10, -12), Point("Roic", 50) with { Unit = "ratio" }
        ], Now);
        Assert.Equal(3, result.Trends.Count);
        Assert.Equal(10m, result.Trends.Single(t => t.Metric == "Revenue").ChangePercent);
        Assert.Null(result.Trends.Single(t => t.Metric == "Cash").ChangePercent);
        Assert.Equal(1, result.TrendSignal);
    }

    [Fact]
    public void Fii_uses_only_known_nav_and_ignores_per_share_series_across_splits()
    {
        var points = new[] { Point("NAVPerShare", 100, -3), Point("NAVPerShare", 90, -1), Point("NAVPerShare", 80),
            Point("Close", 72) with { Date = Date.AddDays(5) }, Point("DistributionPerShare", 1, -3), Point("DistributionPerShare", .75m) };
        var history = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, points, Now);
        Assert.Equal(-1, history.TrendSignal);
        Assert.Equal(.90m, Assert.Single(history.Multiples).Value);
        var adjusted = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, points, Now, lastCorporateAction: Date.AddMonths(-2));
        Assert.Empty(adjusted.Trends);
        var indicative = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, points.Where(p => p.Metric != "Close"), Now, 72);
        Assert.Null(Assert.Single(indicative.Multiples).Date);
        Assert.Equal(0, indicative.RelativeSignal);
    }

    [Fact]
    public void Twelve_complete_months_and_a_current_dated_price_are_required_for_yield()
    {
        var payments = Enumerable.Range(1, 12).Select(i => Point("DistributionPerShare", .80m, -i)).ToArray();
        var price = Point("Close", 80m);
        var full = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, [..payments, price], Now).Distributions!;
        Assert.Equal(12, full.Months);
        Assert.Equal(9.60m, full.AnnualPerShare);
        Assert.Equal(12m, full.YieldPercent);
        var partial = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, [..payments.Skip(1), price], Now).Distributions!;
        Assert.Null(partial.AnnualPerShare);
        Assert.Null(partial.YieldPercent);
        var stale = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii, [..payments, Point("Close", 80, -2)], Now, 80).Distributions!;
        Assert.Null(stale.YieldPercent);
    }

    [Fact]
    public void A_low_multiple_needs_consistent_references_and_cannot_overrule_deterioration()
    {
        var ratio = new RelativeMultiple("PriceBook", Date, .8m, 1, 6, 1.1m, 3, "CVM");
        Assert.Equal(.25m, new ContributionFinancialHistory([], [ratio]).Adjustment);
        Assert.Equal(0, new ContributionFinancialHistory([], [ratio with { Date = null }]).Adjustment);
        Assert.Equal(0, new ContributionFinancialHistory([], [ratio with { PeerMedian = .5m }]).Adjustment);
        var weak = ContributionFinancialHistoryCalculator.Calculate(AssetType.Stock,
            [Point("NetIncome", 100, -12), Point("NetIncome", 50), Point("Revenue", 100, -12), Point("Revenue", 70)], Now);
        Assert.Equal(-1m, (weak with { Multiples = [ratio] }).Adjustment);
    }

    [Fact]
    public void Ratios_use_separate_medians_one_value_per_month_and_only_comparable_peers()
    {
        ContributionCandidate Candidate(string ticker, decimal pe, EconomicSector sector)
        {
            var stock = new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), ticker, AssetClass.BrazilianStock,
                10000, 50, 100, 100, 100, false, [], AssetType.Stock, SectorCategory: sector);
            var history = ContributionFinancialHistoryCalculator.Calculate(AssetType.Stock, [
                Point("PriceEarnings", pe), Point("PriceEarnings", 8, -1), Point("PriceEarnings", 20, -2),
                Point("PriceEarnings", 10, -3), Point("PriceEarnings", 2, -3) with { Date = Date.AddMonths(-3).AddDays(4) },
                Point("PriceBook", 2), Point("PriceBook", 1, -1), Point("EvEbitda", 10, -3)
            ], Now);
            return stock with { CandidateIntelligence = CandidateIntelligence.Unavailable(stock) with { History = history } };
        }
        var group = ContributionFinancialHistoryCalculator.ComparePeers([
            Candidate("AAA", 5, EconomicSector.Technology), Candidate("BBB", 12, EconomicSector.Technology),
            Candidate("CCC", 14, EconomicSector.Technology), Candidate("DDD", 100, EconomicSector.Energy)]);
        var result = group[0].CandidateIntelligence!.History!;
        var pe = result.Multiples.Single(x => x.Metric == "PriceEarnings");
        Assert.Equal(3, pe.HistoricalMonths);
        Assert.Equal(8m, pe.HistoricalMedian);
        Assert.Equal(13m, pe.PeerMedian);
        Assert.Equal(2, pe.Peers);
        Assert.Null(result.Multiples.Single(x => x.Metric == "PriceBook").HistoricalMedian);
        Assert.DoesNotContain(result.Multiples, x => x.Metric == "EvEbitda");
        Assert.Null(group[3].CandidateIntelligence!.History!.Multiples.First().PeerMedian);
        Assert.Equal(0, result.RelativeSignal); // P/VP is neutral against peers.
        var prompt = ContributionIntelligencePrompt.BuildAllocationProposal(Guid.NewGuid(), 100, group, []);
        Assert.Contains("localHistory", prompt);
        Assert.Contains("historicalMedian", prompt);
    }

    [Fact]
    public void Corroborated_trends_break_ties_after_worker_round_trip_without_overriding_a_block()
    {
        ContributionCandidate Stock(string name, decimal current)
        {
            var c = new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), name, AssetClass.BrazilianStock, 10000, 50, 100, 100, 100, false, [], AssetType.Stock);
            var history = ContributionFinancialHistoryCalculator.Calculate(AssetType.Stock,
                [Point("Revenue", 10, -12), Point("Revenue", current), Point("NetIncome", 10, -12), Point("NetIncome", current)], Now);
            var enriched = c with { CandidateIntelligence = CandidateIntelligence.Unavailable(c) with { History = history } };
            return JsonSerializer.Deserialize<PersistedContributionCandidate>(JsonSerializer.Serialize(PersistedContributionCandidate.From(enriched)))!.ToRuntime();
        }
        var weak = Stock("AAA", 5);
        var strong = Stock("ZZZ", 15);
        var service = new PortfolioDecisionService();
        Assert.Equal(strong.AssetId, service.DecideDeterministically(100, [weak, strong]).RecommendedScenario!.Allocations.Single().AssetId);
        Assert.Equal(weak.AssetId, service.DecideDeterministically(100, [weak, strong with { HasBlock = true }]).RecommendedScenario!.Allocations.Single().AssetId);
    }

    [Fact]
    public void Monthly_median_requires_three_closed_active_months_and_limits_outliers()
    {
        ContributionMonth[] buys = [new(Date, 5000), new(Date.AddMonths(-7), 10), new(Date.AddMonths(-1), 60),
            new(Date.AddMonths(-1), 40), new(Date.AddMonths(-2), 99999)];
        Assert.Null(ContributionPlanning.Estimate(Date, buys).MonthlyAmount);
        var result = ContributionPlanning.Estimate(Date, [..buys, new(Date.AddMonths(-6), 120)]);
        Assert.Equal(3, result.ActiveMonths);
        Assert.Equal(120m, result.MonthlyAmount);
    }

    [Fact]
    public void Projection_begins_after_the_published_allocation_and_leaves_blocked_budgets_unallocated()
    {
        var context = new ContributionPlanningContext(Date, new(4, 100), new(0,0,0,0,0,0,null,null,null,[]),
            [new(AssetClass.BrazilianStock, 50, 600, true, null), new(AssetClass.Fii, 50, 300, true, 10)]);
        var plan = ContributionPlanning.Project(context, [new(AssetClass.Fii, 100)]);
        Assert.Equal(20m, plan.InitialDeviation);
        Assert.Equal(6, plan.Months.Count);
        Assert.Equal(Date.AddMonths(1), plan.Months[0].Month);
        Assert.Equal(AssetClass.Fii, Assert.Single(plan.Months[0].Classes).AssetClass);
        Assert.Equal(0m, plan.Months[1].Deviation);
        Assert.All(plan.Months, m => Assert.Equal(100m, m.Classes.Sum(c => c.Amount) + m.Unallocated));
        var blocked = ContributionPlanning.Project(context with { Classes = [context.Classes[0], context.Classes[1] with { Eligible = false }] }, []);
        Assert.All(blocked.Months, m => Assert.Equal(100m, m.Unallocated));
        Assert.Empty(ContributionPlanning.Project(context with { Pace = new(1, null) }, []).Months);
    }
}
