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
}
