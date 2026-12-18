using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Prumo.Application.Contributions;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Worker;

namespace Prumo.Domain.Tests;

public sealed class ContributionOptimizerTests
{
    private static readonly ContributionIntelligenceMetadata Metadata = new("test", "v1", "test", "fake", "fake", DateTimeOffset.UtcNow);

    private static ContributionCandidate Candidate(string ticker, AssetClass assetClass, decimal value, decimal target, decimal budget = 2000m)
        => new(CandidateIdentity.Known(Guid.NewGuid()), ticker, assetClass, value, value / 100m,
            value / 100m, target, budget, false, [], HasPosition: value > 0);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stock_cannot_absorb_a_single_share_or_an_unpriced_remainder(bool priced)
    {
        var bank = Candidate("ITUB4", AssetClass.BrazilianStock, 20000, 100, 4500)
            with { AssetType = AssetType.Stock, UnitPrice = priced ? 24.19m : null };
        var oil = Candidate("PETR4", AssetClass.BrazilianStock, 1000, 100, 4500)
            with { AssetType = AssetType.Stock, UnitPrice = 41.83m };
        var decision = new PortfolioDecisionService().DecideDeterministically(4500, [bank, oil]);
        var allocation = Assert.Single(decision.RecommendedScenario!.Allocations);
        Assert.Equal(oil.CandidateKey, allocation.Key);
        Assert.Equal(4475.81m, allocation.Amount);
        Assert.Throws<InvalidOperationException>(() => AllocationProposalValidator.Validate(
            Proposal(new(bank.CandidateKey, 24.19m), new(oil.CandidateKey, 4475.81m)), 4500, [bank, oil]));
        Assert.Single(AllocationProposalValidator.Validate(
            Proposal(new AllocationProposalAllocation(bank.CandidateKey, 48.38m)), 4500, [bank, oil]));
        if (priced)
            Assert.Null(new PortfolioDecisionService().DecideDeterministically(48, [bank]).RecommendedScenario);
    }

    private static ContributionCandidate[] Balanced() =>
        [Candidate("AAA3", AssetClass.BrazilianStock, 5000, 50), Candidate("BBB11", AssetClass.Fii, 5000, 50)];

    private static AllocationProposal Proposal(params AllocationProposalAllocation[] allocations)
        => new("Allocate", allocations, "O aporte considera o desvio das classes.", ["class_gap"], "medium",
            ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata);

    [Theory]
    [InlineData("deterministic-configured")]
    [InlineData("ai-timeout")]
    [InlineData("ai-inferior-allocation")]
    public void Worker_publishes_the_optimized_reference_even_with_a_legacy_concentrated_baseline(string code)
    {
        var candidates = Balanced();
        var portfolio = Guid.NewGuid();
        var decision = new PortfolioDecisionService().DecideDeterministically(2000, candidates);
        var baseline = new ContributionGuidance(ContributionGuidanceStatus.Calculated, portfolio, 2000,
            [new(candidates[0].AssetId, "AAA3", AssetClass.BrazilianStock, 2000, "legacy", [])],
            [], 0, ContributionAllocationStyle.Concentrated, [], [], "1", [], DateTimeOffset.UtcNow);
        var guidance = new PersistedContributionGuidance(portfolio, 2000, "s", "t", "i", "test", "pending", "pending", "Pending", "pending", "{}");
        ContributionGuidanceWorker.ApplyFallback(guidance, decision, "test", code, new(baseline, [], candidates), code);
        Assert.Equal(2, guidance.Allocations.Count);
        Assert.All(guidance.Allocations, a => Assert.Equal(1000m, a.Amount));
        using var json = JsonDocument.Parse(guidance.MetadataJson);
        Assert.Equal("SplitContribution", json.RootElement.GetProperty("decisionType").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("finalProjection").GetProperty("Impact").GetProperty("ClassDeviationAfter").GetDecimal());
        Assert.Equal(code, json.RootElement.GetProperty("fallbackReason").GetString());
    }

    [Fact]
    public void Review_allows_less_gap_correction_when_it_reduces_concentration()
    {
        var stock = Candidate("AAA3", AssetClass.BrazilianStock, 4000, 50);
        var a = Candidate("BBB11", AssetClass.Fii, 3000, 50) with { CurrentClassWeight = 60 };
        var b = Candidate("CCC11", AssetClass.Fii, 3000, 50) with { CurrentClassWeight = 60 };
        var check = ContributionQualityValidator.Evaluate([stock, a, b],
            [new(stock.Identity, 2000)], [new(stock.Identity, 1500), new(a.Identity, 500)]);
        Assert.True(check.DeviationDifference > 2);
        Assert.True(check.LargestPositionDifference < 0);
        Assert.True(check.Accepted);
    }

    [Fact]
    public void Budget_valid_but_inferior_revision_cannot_replace_the_balanced_plan()
    {
        var candidates = Balanced();
        var initial = new PortfolioDecisionService().DecideDeterministically(2000, candidates).RecommendedScenario!.Allocations;
        var review = new AllocationReview("Revise", [new(candidates[0].CandidateKey, 2000)], "Concentrar na primeira classe.",
            [], ContributionIntelligenceAvailability.IntelligenceAvailable, Metadata);
        var result = AllocationReviewResolver.Resolve(initial, review, 2000, candidates);
        Assert.False(result.ReviewAccepted);
        Assert.Equal(initial, result.FinalAllocations);
        Assert.Equal("class-deviation", result.QualityCheck!.Code);
        Assert.Equal(16.67m, decimal.Round(result.QualityCheck.DeviationDifference, 2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_explains_rejection_and_retries_once_before_fallback(bool correctOnRetry)
    {
        var candidates = Balanced();
        var decision = new PortfolioDecisionService().DecideDeterministically(2000, candidates);
        var options = ContributionGuidanceWorker.BuildScenarioOptions(decision);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var metrics = new WorkerMetrics();
        using var worker = new ContributionGuidanceWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ContributionGuidanceWorker>.Instance, metrics);
        var provider = new TestProvider(correctOnRetry);
        var operation = worker.ProposeValidatedAllocationAsync(provider, Guid.NewGuid(), 2000, candidates,
            options, InvestorPolicy.Current, TestContext.Current.CancellationToken);
        if (correctOnRetry)
        {
            var result = await operation;
            Assert.Equal(1, result.RetryCount);
            Assert.Equal(2, result.Allocations.Count);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ContributionQualityException>(() => operation);
            Assert.Equal("class-deviation", error.Check.Code);
        }
        Assert.Equal(2, provider.Calls);
        Assert.Contains("desvio", provider.Rejection);
    }

    [Fact]
    public async Task Worker_accepts_a_small_tradeoff_on_the_first_attempt()
    {
        var candidates = Balanced();
        var decision = new PortfolioDecisionService().DecideDeterministically(2000, candidates);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var metrics = new WorkerMetrics();
        using var worker = new ContributionGuidanceWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ContributionGuidanceWorker>.Instance, metrics);
        var provider = new TestProvider(false, Proposal(new(candidates[0].CandidateKey, 1100), new(candidates[1].CandidateKey, 900)));
        var result = await worker.ProposeValidatedAllocationAsync(provider, Guid.NewGuid(), 2000, candidates,
            ContributionGuidanceWorker.BuildScenarioOptions(decision), InvestorPolicy.Current, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.RetryCount);
        Assert.Equal(1, provider.Calls);
        Assert.Contains(result.Allocations, a => a.Amount == 1100);
    }

    private sealed class TestProvider(bool correctOnRetry, AllocationProposal? first = null) : IContributionIntelligenceProvider
    {
        public int Calls { get; private set; }
        public string? Rejection { get; private set; }
        public Task<ContributionIntelligenceResult> EvaluateAsync(Guid portfolioId, decimal amount, IReadOnlyList<ContributionCandidate> candidates,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<AllocationProposal> ProposeAllocationAsync(Guid portfolioId, decimal amount, IReadOnlyList<ContributionCandidate> candidates,
            IReadOnlyList<ContributionScenarioOption> references, InvestorPolicy? policy = null, string? rejectionReason = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Rejection = rejectionReason;
            if (Calls == 1 && first is not null) return Task.FromResult(first);
            return Task.FromResult(correctOnRetry && Calls == 2
                ? Proposal(new(candidates[0].CandidateKey, 1000), new(candidates[1].CandidateKey, 1000))
                : Proposal(new AllocationProposalAllocation(candidates[0].CandidateKey, amount)));
        }
    }

    [Fact]
    public void Three_class_projection_reconciles_cents_and_is_order_independent()
    {
        ContributionCandidate[] candidates = [
            Candidate("A", AssetClass.BrazilianStock, 3333, 33.33m),
            Candidate("B", AssetClass.Fii, 3333, 33.33m),
            Candidate("C", AssetClass.International, 3334, 33.34m)];
        var service = new PortfolioDecisionService();
        var first = service.DecideDeterministically(1234.57m, candidates).RecommendedScenario!;
        var second = service.DecideDeterministically(1234.57m, candidates.Reverse().ToArray()).RecommendedScenario!;
        Assert.Equal(3, first.Allocations.Count);
        Assert.Equal(1234.57m, first.Allocations.Sum(x => x.Amount));
        Assert.All(first.Allocations, x => Assert.Equal(x.Amount, decimal.Round(x.Amount, 2)));
        Assert.True(first.DeviationAfter < .001m);
        Assert.Equal(first.Allocations, second.Allocations);
    }

    [Fact]
    public void Same_class_optimizer_can_equalize_three_positions_and_avoid_a_blocked_candidate()
    {
        var candidates = new[] { 2000, 3000, 4000, 1000 }.Select((value, index) =>
            Candidate($"T{index}", AssetClass.Fii, value, 100, 6000) with { CurrentClassWeight = 100, HasBlock = index == 3 }).ToArray();
        var decision = new PortfolioDecisionService().DecideDeterministically(6000, candidates);
        var allocations = decision.RecommendedScenario!.Allocations;
        Assert.Equal(3, allocations.Count);
        Assert.True(decision.EvaluatedCompositions > 10);
        Assert.DoesNotContain(allocations, a => a.Key == candidates[3].CandidateKey);
        Assert.All(allocations, a => Assert.Equal(5000m, a.Amount + candidates.Single(c => c.CandidateKey == a.Key).CurrentValue));
        Assert.All(decision.AlternativeScenarios, scenario => Assert.Equal(6000m, scenario.Allocations.Sum(x => x.Amount)));
    }

    [Fact]
    public void Local_unit_prices_are_preserved_and_apply_to_both_engines()
    {
        var candidate = Candidate("AAA3", AssetClass.BrazilianStock, 10000, 100, 100) with { UnitPrice = 33.30m };
        var restored = JsonSerializer.Deserialize<PersistedContributionCandidate>(
            JsonSerializer.Serialize(PersistedContributionCandidate.From(candidate)))!.ToRuntime();
        Assert.Equal(33.30m, restored.UnitPrice);
        var decision = new PortfolioDecisionService().DecideDeterministically(100, [restored]);
        Assert.Equal(99.90m, Assert.Single(decision.RecommendedScenario!.Allocations).Amount);
        Assert.Throws<InvalidOperationException>(() => AllocationProposalValidator.Validate(
            Proposal(new AllocationProposalAllocation(candidate.CandidateKey, 100)), 100, [restored]));
        Assert.Single(AllocationProposalValidator.Validate(Proposal(new AllocationProposalAllocation(candidate.CandidateKey, 99.90m)), 100, [restored]));
        Assert.Null(new PortfolioDecisionService().DecideDeterministically(10, [restored]).RecommendedScenario);
    }

    [Fact]
    public void Partial_budget_is_not_redirected_to_a_blocked_or_unfunded_class()
    {
        var candidates = Balanced();
        candidates[0] = candidates[0] with { ClassBudget = 123.45m };
        candidates[1] = candidates[1] with { HasBlock = true };
        var decision = new PortfolioDecisionService().DecideDeterministically(2000, candidates);
        var allocation = Assert.Single(decision.RecommendedScenario!.Allocations);
        Assert.Equal(123.45m, allocation.Amount);
        Assert.Equal(candidates[0].CandidateKey, allocation.Key);
        Assert.True(ContributionQualityValidator.Evaluate(candidates, [allocation], []).Accepted);
    }

    [Fact]
    public void Quality_checks_concentration_in_same_class_and_preserves_equivalent_alternatives()
    {
        var a = Candidate("A", AssetClass.Fii, 5000, 100) with { CurrentClassWeight = 100 };
        var b = a with { Ticker = "B", Identity = CandidateIdentity.Known(Guid.NewGuid()) };
        CandidateAllocation[] split = [new(a.Identity, 1000), new(b.Identity, 1000)];
        var result = ContributionQualityValidator.Evaluate([a,b], split, [new(a.Identity, 2000)]);
        Assert.False(result.Accepted);
        Assert.Equal("concentration", result.Code);
        Assert.True(ContributionQualityValidator.Evaluate([a,b], [new(a.Identity, 2000)], [new(b.Identity, 2000)]).Accepted);
    }

    [Fact]
    public void Stale_and_conflicting_metrics_are_flagged()
    {
        var a = Candidate("AAA", AssetClass.BrazilianStock, 5000, 100) with { AssetType = AssetType.Stock, CurrentClassWeight = 100 };
        var b = a with { Ticker = "BBB", Identity = CandidateIdentity.Known(Guid.NewGuid()) };
        var context = CandidateIntelligence.Unavailable(b) with
        {
            Freshness = new("test", new Dictionary<string, MetricApplicability> { ["NetIncome"] = MetricApplicability.Stale },
                new Dictionary<CandidateIntelligenceDimension, MetricApplicability>()),
            MetricEvidence = [new("NetIncome", null, [], MetricEvidenceResolutionStatus.Conflict)]
        };
        b = b with { CandidateIntelligence = context };
        var check = ContributionQualityValidator.Evaluate([a, b], [new(a.Identity, 2000)], [new(b.Identity, 2000)]);
        Assert.Contains(check.Warnings, text => text.Contains("desatualizados"));
        Assert.Contains(check.Warnings, text => text.Contains("conflitantes"));
        Assert.Contains(check.Warnings, text => text.Contains("sem preço local"));
    }

    [Fact]
    public void Caution_cannot_replace_an_equivalent_neutral_candidate_without_a_gain()
    {
        var a = Candidate("AAA", AssetClass.Fii, 5000, 100) with { CurrentClassWeight = 100 };
        var b = a with { Ticker = "BBB", Identity = CandidateIdentity.Known(Guid.NewGuid()),
            CurrentAssessments = [new("High", "Monitor", "Caution", "alert", "", "", .9m, [])] };
        var check = ContributionQualityValidator.Evaluate([a, b], [new(a.Identity, 2000)], [new(b.Identity, 2000)]);
        Assert.Equal("dominated", check.Code);
        Assert.False(check.Accepted);
        Assert.Contains("cautela", check.Explanation);
        Assert.Contains("100 p.p.", check.Explanation);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(41, false)]
    public void Caution_difference_is_measured_in_points_of_the_contribution(int shift, bool accepted)
    {
        var a = Candidate("AAA", AssetClass.Fii, 5000, 100) with { CurrentClassWeight = 100 };
        var b = a with { Ticker = "BBB", Identity = CandidateIdentity.Known(Guid.NewGuid()),
            CurrentAssessments = [new("High", "Monitor", "Caution", "alert", "", "", .9m, [])] };
        var check = ContributionQualityValidator.Evaluate([a, b], [new(a.Identity, 1000), new(b.Identity, 1000)],
            [new(a.Identity, 1000 - shift), new(b.Identity, 1000 + shift)]);
        Assert.Equal(accepted, check.Accepted);
    }

    [Theory]
    [InlineData(120, true)]
    [InlineData(360, false)]
    public void Geographic_concentration_requires_a_material_loss_with_complete_coverage(int shift, bool accepted)
    {
        var largest = Candidate("AAA", AssetClass.BrazilianStock, 6000, 100) with
            { CurrentClassWeight = 100, GeographicExposures = [new("BR", 100)] };
        var a = Candidate("BBB", AssetClass.BrazilianStock, 2000, 100) with
            { CurrentClassWeight = 100, GeographicExposures = [new("BR", 100)] };
        var b = Candidate("CCC", AssetClass.BrazilianStock, 2000, 100) with
            { CurrentClassWeight = 100, GeographicExposures = [new("US", 100)] };
        CandidateAllocation[] reference = [new(a.Identity, 1000), new(b.Identity, 1000)];
        CandidateAllocation[] proposal = [new(a.Identity, 1000 + shift), new(b.Identity, 1000 - shift)];
        var check = ContributionQualityValidator.Evaluate([largest, a, b], reference, proposal);
        Assert.Equal(accepted, check.Accepted);
        if (!accepted) Assert.Contains("geográfica", check.Explanation);
        Assert.True(ContributionQualityValidator.Evaluate([largest with { GeographicExposures = null }, a, b], reference, proposal).Accepted);
    }

    [Fact]
    public void Quality_rejects_a_claim_that_contradicts_the_calculated_change()
    {
        var candidates = Balanced();
        CandidateAllocation[] allocation = [new(candidates[0].Identity, 1000)];
        var check = ContributionQualityValidator.Evaluate(candidates, allocation, allocation, "O aporte reduz o desvio das classes.");
        Assert.False(check.Accepted);
        Assert.Equal("contradictory-reason", check.Code);
    }

    [Fact]
    public void Small_contribution_can_still_buy_a_single_fii_unit_when_two_shares_do_not_fit()
    {
        var candidates = Balanced().Select(c => c with { UnitPrice = 60 }).ToArray();
        var plan = new PortfolioDecisionService().DecideDeterministically(100, candidates);
        var allocation = Assert.Single(plan.RecommendedScenario!.Allocations);
        Assert.Equal(candidates[1].CandidateKey, allocation.Key);
        Assert.Equal(60m, allocation.Amount);
    }

    [Fact]
    public void Randomized_plans_preserve_cents_blocks_class_limits_and_lots()
    {
        var random = new Random(47);
        for (var trial = 0; trial < 60; trial++)
        {
            var amount = random.Next(1, 200000) / 100m;
            var candidates = new List<ContributionCandidate>();
            foreach (var assetClass in new[] { AssetClass.Fii, AssetClass.BrazilianStock, AssetClass.International })
            {
                var budget = random.Next(1, 150000) / 100m;
                for (var i = 0; i < 4; i++)
                    candidates.Add(Candidate($"{assetClass}{i}", assetClass, random.Next(0, 2000), assetClass == AssetClass.Fii ? 40 : 30, budget)
                        with { HasBlock = random.Next(4) == 0, UnitPrice = i % 2 == 0 ? random.Next(1, 15000) / 100m : null });
            }
            var decision = new PortfolioDecisionService().DecideDeterministically(amount, candidates);
            if (decision.RecommendedScenario is null) continue;
            foreach (var plan in decision.AlternativeScenarios.Prepend(decision.RecommendedScenario))
            {
                var allocations = plan.Allocations.Select(a => new AllocationProposalAllocation(a.Key, a.Amount)).ToArray();
                Assert.Equal(plan.Allocations, AllocationProposalValidator.Validate(Proposal(allocations), amount, candidates));
            }
        }
    }
}
