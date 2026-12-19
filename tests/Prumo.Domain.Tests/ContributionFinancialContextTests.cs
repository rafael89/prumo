using System.Text.Json;
using Prumo.Application.Contributions;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class ContributionFinancialContextTests
{
    private static readonly DateOnly Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);

    private static MetricEvidenceResolution Row(string metric, decimal value,
        FinancialPeriodType period = FinancialPeriodType.Ttm, string currency = "BRL", DateOnly? date = null)
        => new(metric, new(metric, value, "currency", currency, date ?? Date, date ?? Date, period, null, null,
            MetricEvidenceSourceType.Document, null, null, .9m), [], MetricEvidenceResolutionStatus.Resolved);

    private static ContributionCandidate Stock(params MetricEvidenceResolution[] rows)
    {
        var c = new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "TEST3", AssetClass.BrazilianStock,
            100, 10, 20, 30, 100, false, [], AssetType.Stock, "Energy");
        return c with
        {
            CandidateIntelligence = CandidateIntelligence.Unavailable(c) with
            {
                MetricEvidence = rows,
                Freshness = new("test", rows.ToDictionary(x => x.Metric, _ => MetricApplicability.Available),
                    new Dictionary<CandidateIntelligenceDimension, MetricApplicability>())
            }
        };
    }

    private static JsonElement Context(ContributionCandidate c, bool review = false)
    {
        var prompt = review
            ? ContributionIntelligencePrompt.BuildAllocationReview(Guid.NewGuid(), 100, [c], [], InvestorPolicy.Current,
                CompositionProjectionEvaluator.Project([c], []))
            : ContributionIntelligencePrompt.BuildAllocationProposal(Guid.NewGuid(), 100, [c], []);
        using var doc = JsonDocument.Parse(prompt[(prompt.LastIndexOf("\n{", StringComparison.Ordinal) + 1)..]);
        return doc.RootElement.GetProperty("eligibleCandidates")[0].Clone();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Same_currency_and_period_support_derived_indicators(bool review)
    {
        var c = Stock(Row("Revenue", 200), Row("Ebitda", 50), Row("NetIncome", 20),
            Row("Cash", 10, FinancialPeriodType.PointInTime), Row("TotalDebt", 85, FinancialPeriodType.PointInTime),
            Row("Equity", 80, FinancialPeriodType.PointInTime));
        var derived = Context(c, review).GetProperty("financialContext").GetProperty("derived");
        Assert.Equal(10, derived.GetProperty("netMarginPercent").GetDecimal());
        Assert.Equal(25, derived.GetProperty("ebitdaMarginPercent").GetDecimal());
        Assert.Equal(25, derived.GetProperty("returnOnClosingEquityPercent").GetDecimal());
        Assert.Equal(1.5m, derived.GetProperty("netDebtToEbitda").GetDecimal());
        var bank = Context(c with { SectorCategory = EconomicSector.Financials }, review);
        Assert.False(bank.GetProperty("financialContext").GetProperty("derived").TryGetProperty("netDebtToEbitda", out _));
    }

    [Fact]
    public void Mixed_periods_currency_future_and_conflicts_never_generate_ratios()
    {
        var c = Stock(Row("Revenue", 150), Row("NetIncome", 30, currency: "USD"),
            Row("Ebitda", 50, FinancialPeriodType.Quarterly), Row("Equity", 90, FinancialPeriodType.PointInTime)
                with { Status = MetricEvidenceResolutionStatus.Conflict },
            Row("Cash", 10, FinancialPeriodType.PointInTime, date: Date.AddMonths(2)));
        foreach (var review in new[] { false, true })
        {
            var financial = Context(c, review).GetProperty("financialContext");
            Assert.False(financial.TryGetProperty("derived", out _));
            var metrics = financial.GetProperty("metrics").EnumerateArray().ToDictionary(x => x[0].GetString()!);
            Assert.Equal("Conflict", metrics["Equity"][1].GetString());
            Assert.Equal("Future", metrics["Cash"][1].GetString());
        }
        var warnings = ContributionFinancialContext.Limitations(c, DateTimeOffset.UtcNow);
        Assert.Contains(warnings, x => x.Contains("divergências"));
        Assert.Contains(warnings, x => x.Contains("data futura"));
    }

    [Fact]
    public void Old_values_are_checked_again_even_if_saved_as_available()
    {
        var old = Date.AddYears(-3);
        var c = Stock(Row("Revenue", 100, date: old), Row("NetIncome", 20, date: old));
        var financial = Context(c).GetProperty("financialContext");
        Assert.False(financial.TryGetProperty("derived", out _));
        Assert.All(financial.GetProperty("metrics").EnumerateArray(), m => Assert.Equal("Stale", m[1].GetString()));
    }

    [Fact]
    public void Radar_keeps_critical_cases_and_removes_neutral_and_duplicate_assessments()
    {
        var c = Stock();
        var caution = new ContributionAssessmentContext("High", "Review", "Caution", "Risco relevante", "Motivo", "Revisar", .9m, []);
        var neutral = caution with { AttentionPriority = "Low", ActionRequirement = "None", CapitalDecisionImpact = "None", Summary = "Rotina" };
        var monitor = neutral with { ActionRequirement = "Monitor", Summary = "Monitorar" };
        c = c with { CandidateIntelligence = c.CandidateIntelligence! with { Assessments = [neutral, monitor, caution, caution] } };
        var proposal = Context(c).GetProperty("candidateIntelligence");
        var review = Context(c, true).GetProperty("candidateIntelligence");
        Assert.Equal(2, proposal.GetProperty("assessments").GetArrayLength());
        Assert.Equal(2, proposal.GetProperty("omittedAssessmentCount").GetInt32());
        Assert.Equal("Risco relevante", Assert.Single(review.GetProperty("assessments").EnumerateArray()).GetProperty("summary").GetString());
        Assert.Equal(3, review.GetProperty("omittedAssessmentCount").GetInt32());
    }

    [Fact]
    public void Grounded_requires_confirmed_operating_and_price_evidence_risk_and_comparison()
    {
        var stock = Stock(Row("NetIncome", 120)) with { UnitPrice = 10, MatchingCloseDate = Date };
        stock = stock with { CandidateIntelligence = stock.CandidateIntelligence! with
        {
            History = new([], [new("PriceEarnings", Date, 9, 12, 10, 11, 4, "local")])
        }};
        var fund = stock with { Identity = CandidateIdentity.Known(Guid.NewGuid()), Ticker = "TEST11",
            AssetClass = AssetClass.Fii, AssetType = AssetType.Fii };
        var review = new AllocationReview("Confirm", [],
            "TEST3 tem lucro positivo e P/L abaixo da mediana. TEST11 tem risco de crédito e cobertura incerta.",
            ["O risco de queda do lucro limita a comparação."], ContributionIntelligenceAvailability.IntelligenceAvailable,
            new("test", "test", "test", "test", "test", DateTimeOffset.UtcNow))
        { Support = [new("TEST3", "NetIncome", 120), new("TEST3", "PriceEarnings", 9)] };
        string Evaluate(ContributionCandidate c, AllocationReview? r) =>
            ContributionFinancialContext.Conclusion([c, fund], [new(c.Identity, 100)], r, DateTimeOffset.UtcNow);
        Assert.Equal("Grounded", Evaluate(stock, review));
        var recurring = stock with { CandidateIntelligence = Stock(Row("NetIncome.Recurring", 120)).CandidateIntelligence! with
            { History = stock.CandidateIntelligence.History } };
        var supported = review with { Support = [new("TEST3", "NetIncome.Recurring", 120), review.Support[1]] };
        Assert.Equal("Allocation", Evaluate(recurring, supported));
        Assert.Equal("Grounded", Evaluate(recurring, supported with { Reason = review.Reason.Replace("lucro positivo", "lucro recorrente") }));
        Assert.Equal("Allocation", Evaluate(stock, null));
        Assert.Equal("Allocation", Evaluate(stock with { MatchingCloseDate = null }, review));
        Assert.Equal("Allocation", Evaluate(stock with { MatchingCloseDate = Date.AddDays(-60) }, review));
        Assert.Equal("Allocation", Evaluate(stock, review with { Reason = "TEST3 está abaixo da meta." }));
        Assert.Equal("Allocation", Evaluate(stock, review with { Support = [review.Support[1]] }));
        Assert.Equal("Allocation", Evaluate(stock, review with { Support = [new("TEST3", "NetIncome", 121), review.Support[1]] }));
        Assert.Equal("Allocation", Evaluate(stock, review with { Support = [new("TEST3", "DividendYield", 25)] }));
        Assert.Equal("Inconclusive", ContributionFinancialContext.Conclusion([stock], [], review, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Above_target_fund_can_receive_the_entire_budget_on_review_with_verified_evidence()
    {
        var fund = Stock(Row("NetIncome", 500), Row("PriceBook", .92m)) with
        {
            AssetType = AssetType.Fii, AssetClass = AssetClass.Fii, Ticker = "TEST11", UnitPrice = 10,
            MatchingCloseDate = Date, CurrentValue = 10000, CurrentClassWeight = 80, TargetClassWeight = 70,
            ClassBudget = 4500, RecentContributionCount = 1
        };
        var stock = Stock() with { CurrentValue = 20000, ClassBudget = 4500 };
        var held = fund with { Identity = CandidateIdentity.Known(Guid.NewGuid()), Ticker = "OTHER11",
            CurrentValue = 70000, HasBlock = true };
        ContributionCandidate[] candidates = [fund, stock, held];
        var review = new AllocationReview("Revise", [new(fund.CandidateKey, 4500)],
            "TEST11 tem resultado líquido positivo e P/VP de 0,92. TEST3 não tem lucro comparável. O risco é ampliar o excesso em fundos.",
            [], ContributionIntelligenceAvailability.IntelligenceAvailable,
            new("test", "test", "test", "test", "test", DateTimeOffset.UtcNow))
        { Support = [new("TEST11", "NetIncome", 500), new("TEST11", "PriceBook", .92m)] };
        var result = AllocationReviewResolver.Resolve([new(stock.Identity, 4500)], review, 4500, candidates);
        Assert.True(result.ReviewAccepted, result.Warning);
        Assert.Equal(fund.CandidateKey, Assert.Single(result.FinalAllocations).Key);
        Assert.Equal(4500, result.FinalAllocations[0].Amount);
        Assert.Equal("Grounded", ContributionFinancialContext.Conclusion(candidates, result.FinalAllocations, review, DateTimeOffset.UtcNow));
        var generic = review with { Reason = "TEST11 melhora a carteira. TEST3 tem risco." };
        Assert.Equal("Allocation", ContributionFinancialContext.Conclusion(candidates, result.FinalAllocations, generic, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Unselected_fund_keeps_operating_metrics_and_partial_income_in_review()
    {
        var c = Stock(Row("NetAssetValue", 120), Row("NAVPerShare", 10)) with
            { AssetClass = AssetClass.Fii, AssetType = AssetType.Fii, Ticker = "TEST11" };
        var history = new ContributionFinancialHistory([], [], new(11, null, null, null)
            { ObservedPerShare = 6.6m, Payments = 11 });
        c = c with { CandidateIntelligence = c.CandidateIntelligence! with { History = history } };
        var proposal = Context(c).GetProperty("financialContext");
        var review = Context(c, true).GetProperty("financialContext");
        Assert.Equal(proposal.GetRawText(), review.GetRawText());
        Assert.Equal(2, review.GetProperty("metrics").GetArrayLength());
        Assert.Equal(6.6m, review.GetProperty("localHistory").GetProperty("distributions")[0].GetProperty("observedPerShare").GetDecimal());
        Assert.Equal(66m, Assert.Single(history.HistoricalIncome(100, 10)).Total);
        Assert.Empty(history.HistoricalIncome(104, 10));
    }

    [Fact]
    public void Partial_thesis_retains_the_comparison_without_price_claims()
    {
        Assert.Equal("A vacância de TEST11 caiu. Há risco de crédito.",
            ContributionFinancialContext.QualitativeComparison("A vacância de TEST11 caiu. Está barato. Há risco de crédito."));
    }
}
