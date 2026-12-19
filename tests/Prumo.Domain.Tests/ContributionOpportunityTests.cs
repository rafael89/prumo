using Prumo.Application.Contributions;
using Prumo.Application.Portfolio;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class ContributionOpportunityTests
{
    private static readonly ContributionIntelligenceMetadata Metadata = new("test", "test", "test", "test", "test", DateTimeOffset.UtcNow);
    private static ContributionCandidate[] Portfolio()
    {
        var health = new PortfolioHealthResult(PortfolioHealthStatus.Unbalanced,
            [new(AssetClass.BrazilianStock, 20, 30, -10, 10, AllocationDeviationDirection.Underweight),
             new(AssetClass.Fii, 80, 70, 10, 10, AllocationDeviationDirection.Overweight)], null, [], "1", DateTimeOffset.UtcNow);
        var caps = ContributionGuidanceCalculator.ClassBudgets(4500, health, []);
        return [
            new(CandidateIdentity.Known(Guid.NewGuid()), "AAA3", AssetClass.BrazilianStock, 20000, 20, 20, 30,
                caps[AssetClass.BrazilianStock], false, [], AssetType.Stock) { UnitPrice = 10 },
            new(CandidateIdentity.Known(Guid.NewGuid()), "BBB11", AssetClass.Fii, 10000, 10, 80, 70,
                caps[AssetClass.Fii], false, [], AssetType.Fii, RecentContributionCount: 2) { UnitPrice = 10 },
            new(CandidateIdentity.Known(Guid.NewGuid()), "CCC11", AssetClass.Fii, 70000, 70, 80, 70,
                caps[AssetClass.Fii], true, [], AssetType.Fii)
        ];
    }

    [Theory]
    [InlineData(0, 4500)]
    [InlineData(2000, 2500)]
    [InlineData(4500, 0)]
    [InlineData(0, 1500)]
    [InlineData(0, 0)]
    public void Targets_do_not_reserve_or_veto_either_class(decimal stocks, decimal funds)
    {
        var c = Portfolio();
        var proposed = new[] { new AllocationProposalAllocation(c[0].CandidateKey, stocks),
            new AllocationProposalAllocation(c[1].CandidateKey, funds) }.Where(a => a.Amount > 0).ToArray();
        var result = AllocationProposalValidator.Validate(new(proposed.Length == 0 ? "NoAction" : "Allocate", proposed,
            "Comparação de risco e renda.", ["income", "risk"], "medium",
            ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata), 4500, c);
        var check = ContributionQualityValidator.Evaluate(c, [new(c[0].Identity, 4500)], result);
        Assert.True(check.Accepted, check.Explanation);
        Assert.Equal(stocks, result.Where(a => a.Key == c[0].CandidateKey).Sum(a => a.Amount));
        Assert.Equal(funds, result.Where(a => a.Key == c[1].CandidateKey).Sum(a => a.Amount));
        if (funds == 4500) Assert.True(check.DeviationDifference > 2);
    }

    [Fact]
    public void Review_can_abstain_and_limits_cannot_be_bypassed()
    {
        var c = Portfolio();
        var review = new AllocationReview("NoAction", [], "Sem evidências comparáveis.", [],
            ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata);
        var outcome = AllocationReviewResolver.Resolve([new(c[0].Identity, 4500)], review, 4500, c);
        Assert.True(outcome.ReviewAccepted);
        Assert.Empty(outcome.FinalAllocations);
        foreach (var invalid in new[] { c[2], c[1] with { ClassBudget = 1000 }, c[1] with { HasPosition = false },
                     c[1] with { CurrentValue = 0 }, c[1] with { UnitPrice = 19 } })
            Assert.Throws<InvalidOperationException>(() => AllocationProposalValidator.Validate(
                new("Allocate", [new(invalid.CandidateKey, 4500)], "Risco", ["risk"], "medium",
                    ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata), 4500, [invalid]));
    }

    [Fact]
    public void Equivalent_options_favor_gap_and_blocked_deficit_does_not_trap_cash()
    {
        var c = Portfolio();
        c[0] = c[0] with { UnitPrice = 4500, AssetType = AssetType.Etf };
        c[1] = c[1] with { UnitPrice = 4500, CurrentValue = 20000, RecentContributionCount = 0 };
        c[2] = c[2] with { CurrentValue = 60000 };
        var service = new PortfolioDecisionService();
        foreach (var order in new[] { c, c.Reverse().ToArray() })
            Assert.Equal(c[0].CandidateKey, Assert.Single(service.DecideDeterministically(4500, order).RecommendedScenario!.Allocations).Key);
        c[0] = c[0] with { HasBlock = true };
        var allocation = Assert.Single(service.DecideDeterministically(4500, c).RecommendedScenario!.Allocations);
        Assert.Equal(c[1].CandidateKey, allocation.Key);
        Assert.Equal(4500, allocation.Amount);
    }

    [Fact]
    public void Liquidation_is_a_caution_even_without_an_explicit_block_but_future_events_are_excluded()
    {
        var now = DateTimeOffset.UtcNow;
        var c = Portfolio()[1];
        ContributionCandidate WithEvent(DateTimeOffset date) => c with
        {
            AnalysisAt = now,
            CandidateIntelligence = CandidateIntelligence.Unavailable(c) with
            {
                RecentEvents = [new(Guid.NewGuid(), InvestmentEventType.Liquidation, date, "Encerramento", [], [])]
            }
        };
        Assert.Contains("liquidação", ContributionGuidanceCalculator.AlternativeContext(WithEvent(now)));
        Assert.DoesNotContain("liquidação", ContributionGuidanceCalculator.AlternativeContext(WithEvent(now.AddDays(1))));
        Assert.True(WithEvent(now).EligibleForContribution);
    }

    [Fact]
    public void Independent_review_checks_claims_against_holdings_even_without_a_local_plan()
    {
        var candidates = Portfolio();
        var review = new AllocationReview("Revise", [new(candidates[1].CandidateKey, 4500)],
            "Comprar BBB11 reduz o desvio das classes.", [], ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata);
        var invalid = AllocationReviewResolver.Resolve([], review, 4500, candidates);
        Assert.False(invalid.ReviewAccepted);
        Assert.Equal("contradictory-reason", invalid.QualityCheck!.Code);

        var valid = AllocationReviewResolver.Resolve([], review with
        {
            Reason = "BBB11 amplia o desvio das metas. A comparação favorece a cobertura da renda frente a AAA3."
        }, 4500, candidates);
        Assert.True(valid.ReviewAccepted);
        Assert.Equal(4500, Assert.Single(valid.FinalAllocations).Amount);
        Assert.True(valid.QualityCheck!.DeviationDifference > 0);
    }

    [Fact]
    public void Review_can_replace_the_entire_stock_proposal_with_an_overweight_fund()
    {
        var candidates = Portfolio();
        var review = new AllocationReview("Revise", [new(candidates[1].CandidateKey, 4500)],
            "BBB11 amplia o desvio das metas. A cobertura da renda favorece BBB11 frente a AAA3.",
            [], ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata);
        var result = AllocationReviewResolver.Resolve([new(candidates[0].Identity, 4500)], review, 4500, candidates);
        Assert.True(result.ReviewAccepted);
        var allocation = Assert.Single(result.FinalAllocations);
        Assert.Equal(candidates[1].CandidateKey, allocation.Key);
        Assert.Equal(4500m, allocation.Amount);
    }
}
