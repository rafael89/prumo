using Prumo.Application.Contributions;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class PortfolioDecisionServiceTests
{
    [Fact]
    public void Chooses_reinforce_for_one_held_asset_when_projection_improves()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var result = new PortfolioDecisionService().Decide(100, new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(id), "AAA", AssetClass.Fii, 20, 20, 20, 50, 0, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(CandidateIdentity.Known(other), "BBB", AssetClass.BrazilianStock, 80, 80, 80, 50, 0, false, Array.Empty<ContributionAssessmentContext>())
        }, new[] { (id, 100m) });
        Assert.Equal(PortfolioDecisionType.ReinforceExisting, result.DecisionType);
    }

    [Fact]
    public void Chooses_add_new_for_known_unheld_asset()
    {
        var id = Guid.NewGuid();
        var result = Decide(new ContributionCandidate(CandidateIdentity.Known(id), "AAA", AssetClass.Fii, 0, 0, 0, 100, 0, false, Array.Empty<ContributionAssessmentContext>(), HasPosition: false), (id, 100));
        Assert.Equal(PortfolioDecisionType.AddNewAsset, result.DecisionType);
    }

    [Fact]
    public void Returns_no_action_when_balanced()
    {
        var id = Guid.NewGuid();
        var result = Decide(new ContributionCandidate(CandidateIdentity.Known(id), "AAA", AssetClass.Fii, 100, 100, 100, 100, 0, false, Array.Empty<ContributionAssessmentContext>()), (id, 100));
        Assert.Equal(PortfolioDecisionType.NoAction, result.DecisionType);
    }

    [Fact]
    public void Uses_maintenance_mode_when_classes_are_within_tolerance_and_capital_was_provided()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(first), "VGIP11", AssetClass.Fii, 79, 4, 79, 80, 100, false, Array.Empty<ContributionAssessmentContext>(), AllocationNeedScore: 5, UnderweightScore: 96),
            new ContributionCandidate(CandidateIdentity.Known(second), "BBSE3", AssetClass.BrazilianStock, 21, 3, 21, 20, 100, false, Array.Empty<ContributionAssessmentContext>(), AllocationNeedScore: 0, UnderweightScore: 97)
        });

        Assert.Equal(ContributionRebalanceMode.Maintenance, result.RebalanceMode);
        Assert.NotEqual(PortfolioDecisionType.NoAction, result.DecisionType);
        Assert.Null(result.PrimaryNeed);
        Assert.Equal(81m, result.RecommendedScenario!.Allocations.Single(x => x.AssetId == first).Amount);
        Assert.Equal(19m, result.RecommendedScenario.Allocations.Single(x => x.AssetId == second).Amount);
        Assert.Equal(0m, result.RecommendedScenario.DeviationAfter);
    }

    [Fact]
    public void Splits_a_maintenance_contribution_between_near_equivalent_candidates_when_it_reduces_concentration()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var stock = Guid.NewGuid();
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(first), "AAA", AssetClass.Fii, 39, 4, 76, 77, 100, false, Array.Empty<ContributionAssessmentContext>(), AllocationNeedScore: 0, UnderweightScore: 96),
            new ContributionCandidate(CandidateIdentity.Known(second), "BBB", AssetClass.Fii, 37, 4, 76, 77, 100, false, Array.Empty<ContributionAssessmentContext>(), AllocationNeedScore: 0, UnderweightScore: 96),
            new ContributionCandidate(CandidateIdentity.Known(stock), "CCC", AssetClass.BrazilianStock, 24, 24, 24, 23, 100, false, Array.Empty<ContributionAssessmentContext>(), AllocationNeedScore: 0, UnderweightScore: 76)
        });

        Assert.Equal(ContributionRebalanceMode.Maintenance, result.RebalanceMode);
        Assert.Equal(PortfolioDecisionType.SplitContribution, result.DecisionType);
        Assert.Equal(100m, result.RecommendedScenario!.Allocations.Sum(x => x.Amount));
        Assert.Equal(38m, result.RecommendedScenario.Allocations.Single(x => x.AssetId == first).Amount);
        Assert.Equal(40m, result.RecommendedScenario.Allocations.Single(x => x.AssetId == second).Amount);
        Assert.Equal(22m, result.RecommendedScenario.Allocations.Single(x => x.AssetId == stock).Amount);
        Assert.Equal(0m, result.RecommendedScenario.DeviationAfter);
    }

    [Fact]
    public void Chooses_split_when_recommended_allocations_have_two_assets()
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var candidates = new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(first), "AAA", AssetClass.Fii, 10, 10, 10, 50, 0, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(CandidateIdentity.Known(second), "BBB", AssetClass.Fii, 10, 10, 10, 50, 0, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "CCC", AssetClass.BrazilianStock, 80, 80, 80, 50, 0, false, Array.Empty<ContributionAssessmentContext>())
        };
        var result = new PortfolioDecisionService().Decide(100, candidates, new[] { (first, 50m), (second, 50m) });
        Assert.Equal(PortfolioDecisionType.SplitContribution, result.DecisionType);
    }

    [Fact]
    public void Prefers_same_class_alternative_that_does_not_worsen_severe_concentration()
    {
        var concentrated = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var otherClass = Guid.NewGuid();
        var candidates = new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(concentrated), "AAA", AssetClass.Fii, 60, 60, 70, 80, 100, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(CandidateIdentity.Known(alternative), "BBB", AssetClass.Fii, 10, 10, 70, 80, 100, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(CandidateIdentity.Known(otherClass), "CCC", AssetClass.BrazilianStock, 30, 30, 30, 20, 0, false, Array.Empty<ContributionAssessmentContext>())
        };

        var result = new PortfolioDecisionService().Decide(100, candidates, new[] { (concentrated, 100m) });

        Assert.Equal(alternative, result.RecommendedScenario!.Allocations.Single().AssetId);
    }

    [Fact]
    public void Does_not_send_entire_contribution_to_dominant_asset_when_same_class_alternative_exists()
    {
        var dominant = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var candidates = new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(dominant), "BBSE3", AssetClass.BrazilianStock, 60, 60, 80, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock),
            new ContributionCandidate(CandidateIdentity.Known(alternative), "WEGE3", AssetClass.BrazilianStock, 40, 40, 80, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock),
            new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "HGLG11", AssetClass.Fii, 0, 0, 0, 0, 0, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Fii)
        };

        var result = new PortfolioDecisionService().DecideDeterministically(100, candidates);

        Assert.NotNull(result.RecommendedScenario);
        Assert.Contains(result.RecommendedScenario!.Allocations, x => x.Identity == CandidateIdentity.Known(dominant));
        Assert.Contains(result.RecommendedScenario.Allocations, x => x.Identity == CandidateIdentity.Known(alternative));
        Assert.True(result.RecommendedScenario.Allocations.Single(x => x.Identity == CandidateIdentity.Known(dominant)).Amount <= 50m);
    }

    [Fact]
    public void Exposes_structured_evidence_for_the_decisive_factor()
    {
        var id = Guid.NewGuid();
        var result = Decide(new ContributionCandidate(CandidateIdentity.Known(id), "AAA", AssetClass.Fii, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), HasPosition: false), (id, 100));

        Assert.NotNull(result.DecisionEvidence);
        Assert.Equal(CandidateStructuralFit.DirectlyAddressesPrimaryNeed, result.DecisionEvidence!.StructuralFit);
        Assert.Equal("PrimaryNeedImprovement", result.DecisionEvidence.DecisiveFactor);
    }

    [Fact]
    public void Deterministic_selection_is_independent_of_candidate_order_and_prefers_existing_position_on_tie()
    {
        var external = CandidateIdentity.FromExternal(new("Brapi", "EXT11", "B3", AssetType.Stock));
        var known = CandidateIdentity.Known(Guid.NewGuid());
        var candidates = new[] { Candidate(known, "ZZZ"), Candidate(external, "AAA") };
        var first = new PortfolioDecisionService().DecideDeterministically(100, candidates);
        var second = new PortfolioDecisionService().DecideDeterministically(100, candidates.Reverse().ToArray());

        Assert.Equal(first.RecommendedScenario!.Allocations.Select(x => x.Key), second.RecommendedScenario!.Allocations.Select(x => x.Key));
        Assert.Equal(first.DecisionEvidence!.DecisiveFactor, second.DecisionEvidence!.DecisiveFactor);
        Assert.Equal(known.Key, first.RecommendedScenario.Allocations.Single().Key);
    }

    [Fact]
    public void Generates_a_mathematical_split_for_two_class_deficits()
    {
        var first = CandidateIdentity.Known(Guid.NewGuid());
        var second = CandidateIdentity.FromExternal(new("Brapi", "EXT12", "B3", AssetType.Stock));
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(first, "AAA", AssetClass.Fii, 0, 0, 0, 60, 100, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(second, "BBB", AssetClass.BrazilianStock, 0, 0, 0, 40, 100, false, Array.Empty<ContributionAssessmentContext>())
        });

        Assert.Equal(PortfolioDecisionType.SplitContribution, result.DecisionType);
        Assert.Equal(100m, result.RecommendedScenario!.Allocations.Sum(x => x.Amount));
        Assert.Equal(60m, result.RecommendedScenario.Allocations.Single(x => x.Key == first.Key).Amount);
        Assert.Equal(40m, result.RecommendedScenario.Allocations.Single(x => x.Key == second.Key).Amount);
    }

    [Fact]
    public void Optimizes_cross_class_split_against_projected_class_targets()
    {
        var international = CandidateIdentity.Known(Guid.NewGuid());
        var brazilian = CandidateIdentity.Known(Guid.NewGuid());
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(international, "IVVB11", AssetClass.International, 0, 0, 0, 70, 100, false, Array.Empty<ContributionAssessmentContext>()),
            new ContributionCandidate(brazilian, "WEGE3", AssetClass.BrazilianStock, 0, 0, 0, 30, 100, false, Array.Empty<ContributionAssessmentContext>())
        });

        Assert.Equal(PortfolioDecisionType.SplitContribution, result.DecisionType);
        Assert.Equal(70m, result.RecommendedScenario!.Allocations.Single(x => x.Key == international.Key).Amount);
        Assert.Equal(30m, result.RecommendedScenario.Allocations.Single(x => x.Key == brazilian.Key).Amount);
    }

    [Fact]
    public void Uses_existing_international_target_to_prioritize_ivvb11_automatically()
    {
        var ivvb11 = CandidateIdentity.Known(Guid.NewGuid());
        var result = new PortfolioDecisionService().DecideDeterministically(25, new[]
        {
            new ContributionCandidate(ivvb11, "IVVB11", AssetClass.International, 0, 0, 0, 20, 25, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Etf, HasPosition: false),
            new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "BBSE3", AssetClass.BrazilianStock, 100, 100, 100, 80, 0, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock)
        });

        Assert.Equal(PortfolioDecisionType.AddNewAsset, result.DecisionType);
        Assert.Equal(ivvb11.Key, result.RecommendedScenario!.Allocations.Single().Key);
        Assert.Equal(25m, result.RecommendedScenario.Allocations.Single().Amount);
    }

    [Fact]
    public void Financial_quality_breaks_structural_tie()
    {
        var stronger = Guid.NewGuid();
        var weaker = Guid.NewGuid();
        var snapshot = new CandidateFinancialSnapshot(DateOnly.FromDateTime(DateTime.UtcNow), FinancialPeriodType.Ttm, DateTimeOffset.UtcNow, FinancialDataSource.Provider, NetIncome: 10, Equity: 100);
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(stronger), "AAA", AssetClass.BrazilianStock, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock, FinancialSnapshot: snapshot),
            new ContributionCandidate(CandidateIdentity.Known(weaker), "ZZZ", AssetClass.BrazilianStock, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock, FinancialSnapshot: snapshot with { NetIncome = -10 })
        });

        Assert.Equal(CandidateIdentity.Known(stronger).Key, result.RecommendedScenario!.Allocations.Single().Key);
        Assert.Equal("FinancialQuality", result.DecisionEvidence!.DecisiveFactor);
    }

    [Fact]
    public void Contribution_decision_requires_no_market_provider()
    {
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            Candidate(CandidateIdentity.Known(Guid.NewGuid()), "AAA")
        });
        Assert.NotNull(result.RecommendedScenario);
    }

    [Fact]
    public void Valuation_does_not_change_contribution_winner()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var baseSnapshot = new CandidateFinancialSnapshot(DateOnly.FromDateTime(DateTime.UtcNow), FinancialPeriodType.Ttm, DateTimeOffset.UtcNow, FinancialDataSource.Provider, NetIncome: 10, Equity: 100, PriceEarnings: 5);
        var expensiveSnapshot = baseSnapshot with { PriceEarnings = 500 };
        var service = new PortfolioDecisionService();
        var before = service.DecideDeterministically(100, new[]
        {
            Candidate(CandidateIdentity.Known(first), "AAA") with { FinancialSnapshot = baseSnapshot },
            Candidate(CandidateIdentity.Known(second), "BBB") with { FinancialSnapshot = expensiveSnapshot }
        });
        var after = service.DecideDeterministically(100, new[]
        {
            Candidate(CandidateIdentity.Known(first), "AAA") with { FinancialSnapshot = expensiveSnapshot },
            Candidate(CandidateIdentity.Known(second), "BBB") with { FinancialSnapshot = baseSnapshot }
        });
        Assert.Equal(before.RecommendedScenario!.Allocations.Single().Key, after.RecommendedScenario!.Allocations.Single().Key);
        Assert.Equal("NotUsed", after.DecisionEvidence!.ValuationContext);
    }

    [Fact]
    public void Uses_relative_valuation_only_for_comparable_candidates()
    {
        var cheaper = Guid.NewGuid();
        var expensive = Guid.NewGuid();
        var today = DateTimeOffset.UtcNow;
        var cheapSnapshot = new CandidateFinancialSnapshot(DateOnly.FromDateTime(today.Date), FinancialPeriodType.Ttm, today, FinancialDataSource.Provider, PriceEarnings: 8m);
        var expensiveSnapshot = cheapSnapshot with { PriceEarnings = 30m };
        var result = new PortfolioDecisionService().DecideDeterministically(100, new[]
        {
            new ContributionCandidate(CandidateIdentity.Known(expensive), "EXP", AssetClass.BrazilianStock, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock, SectorCategory: EconomicSector.Technology, FinancialSnapshot: expensiveSnapshot),
            new ContributionCandidate(CandidateIdentity.Known(cheaper), "CHEAP", AssetClass.BrazilianStock, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock, SectorCategory: EconomicSector.Technology, FinancialSnapshot: cheapSnapshot)
        });

        Assert.Equal(CandidateIdentity.Known(cheaper).Key, result.RecommendedScenario!.Allocations.Single().Key);
        Assert.Equal("RelativeValuation", result.DecisionEvidence!.DecisiveFactor);
    }

    [Fact]
    public void Market_price_does_not_change_contribution_winner()
    {
        var first = CandidateIdentity.Known(Guid.NewGuid());
        var second = CandidateIdentity.Known(Guid.NewGuid());
        var snapshot = new CandidateFinancialSnapshot(
            DateOnly.FromDateTime(DateTime.UtcNow),
            FinancialPeriodType.Ttm,
            DateTimeOffset.UtcNow,
            FinancialDataSource.Provider,
            NetIncome: 10,
            Equity: 100,
            PriceEarnings: 5);
        var service = new PortfolioDecisionService();
        var beforePriceChange = new[]
        {
            Candidate(first, "AAA") with { FinancialSnapshot = snapshot },
            Candidate(second, "BBB") with { FinancialSnapshot = snapshot }
        };
        var afterPriceChange = beforePriceChange
            .Select(candidate => candidate with { FinancialSnapshot = snapshot with { PriceEarnings = 500 } })
            .ToArray();

        var before = service.DecideDeterministically(100, beforePriceChange);
        var after = service.DecideDeterministically(100, afterPriceChange);

        Assert.Equal(
            before.RecommendedScenario!.Allocations.Single().Key,
            after.RecommendedScenario!.Allocations.Single().Key);
    }

    [Fact]
    public void Contribution_uses_known_catalog_without_external_discovery()
    {
        var id = Guid.NewGuid();
        var result = Decide(new ContributionCandidate(CandidateIdentity.Known(id), "AAA", AssetClass.Fii, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), HasPosition: false), (id, 100));
        Assert.Equal(PortfolioDecisionType.AddNewAsset, result.DecisionType);
        Assert.DoesNotContain(result.RecommendedScenario!.Allocations, x => x.Identity.Origin == CandidateOrigin.ExternalDiscovery);
    }

    [Fact]
    public void Contribution_does_not_invent_external_candidate_when_catalog_has_no_match()
    {
        var result = new PortfolioDecisionService().DecideDeterministically(100, Array.Empty<ContributionCandidate>());
        Assert.Equal(PortfolioDecisionType.NoAction, result.DecisionType);
        Assert.Empty(result.AlternativeScenarios);
    }

    private static ContributionCandidate Candidate(CandidateIdentity identity, string ticker) => new(identity, ticker, AssetClass.BrazilianStock, 0, 0, 0, 100, 100, false, Array.Empty<ContributionAssessmentContext>(), AssetType.Stock, HasPosition: identity.Origin == CandidateOrigin.KnownCatalog, AllocationNeedScore: 100, UnderweightScore: 100);

    private static PortfolioDecision Decide(ContributionCandidate candidate, (Guid AssetId, decimal Amount) allocation)
        => new PortfolioDecisionService().Decide(100, new[] { candidate }, new[] { allocation });
}
