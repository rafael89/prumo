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

    [Theory]
    [InlineData("Sem cotação datada nem múltiplos confirmados, a confirmação atende apenas ao ajuste patrimonial e não comprova preço atrativo ou renda sustentável.")]
    [InlineData("Nenhum candidato possui preço de fechamento datado nem múltiplos comparados a histórico ou pares, impedindo afirmar desconto ou vantagem financeira de compra.")]
    [InlineData("Não é possível afirmar que TEST11 está caro.")]
    [InlineData("A atratividade do preço permanece incerta.")]
    [InlineData("O desconto não foi comprovado.")]
    [InlineData("Não há vantagem de preço demonstrada, pois nenhum elegível possui data de fechamento confirmada nem múltiplo com data válida.")]
    [InlineData("Há pagamentos regulares, mas sem demonstrar vantagem de preço sobre TEST11.")]
    [InlineData("A escolha reflete preferência qualitativa e não uma vantagem de preço demonstrada.")]
    [InlineData("Não há desconto comprovado.")]
    [InlineData("Nenhum elegível possui múltiplo de entrada com data recente confirmada ou cobertura recorrente de proventos integralmente demonstrada, impedindo afirmar desconto de preço ou sustentabilidade da renda.")]
    [InlineData("Mantemos TEST3 por preferência qualitativa, sem vantagem de preço demonstrada.")]
    [InlineData("Há incerteza sobre a sustentabilidade da renda.")]
    [InlineData("O histórico parcial não garante renda futura.")]
    [InlineData("Há onze pagamentos documentados, sem evidência de sustentabilidade.")]
    [InlineData("A dívida total não foi informada. Isso não comprova endividamento excessivo.")]
    [InlineData("O lucro recorrente cresceu, mas faltam dados para avaliar a atratividade do preço.")]
    public void Qualitative_comparison_preserves_limits_on_both_positive_and_negative_claims(string reason)
        => Assert.Equal(reason, ContributionFinancialContext.QualitativeComparison(reason));

    [Theory]
    [InlineData("TEST11 está barato.")]
    [InlineData("TEST11 está sobreavaliado.")]
    [InlineData("O preço não é atrativo.")]
    [InlineData("Há desconto.")]
    [InlineData("Não há desconto.")]
    [InlineData("A renda é sustentável.")]
    [InlineData("A renda é insustentável.")]
    [InlineData("O retorno é garantido.")]
    [InlineData("Mesmo sem cotação, TEST11 está caro.")]
    [InlineData("Não é possível afirmar desconto, mas TEST11 está barato.")]
    [InlineData("TEST11 garante renda e não há evidência de desconto.")]
    public void Caveats_do_not_authorize_unverified_claims(string claim)
    {
        const string comparison = "TEST11 registrou pagamentos em onze meses.";
        Assert.Equal(comparison, ContributionFinancialContext.QualitativeComparison($"{comparison} {claim}"));
    }

    [Fact]
    public void Filtering_an_unsupported_claim_keeps_paragraphs_headings_and_financial_caveats()
    {
        const string start = "Prefiro TEST3 pela evolução do lucro.";
        const string risk = "## Riscos\nO histórico parcial não garante renda futura.";
        const string caveat = "Não há vantagem de preço demonstrada.";
        Assert.Equal($"{start}\n\n{risk}\n\n{caveat}", ContributionFinancialContext.QualitativeComparison(
            $"{start}\n\n{risk}\n\nEstá barato. {caveat}"));
        Assert.Equal($"{start}\n\n{risk}", ContributionFinancialContext.QualitativeComparison(
            $"{start}\n\nEstá barato.\n{risk}"));
    }

    [Fact]
    public void Balance_below_every_selected_unit_does_not_change_the_validated_purchases()
    {
        var first = Stock() with { Ticker = "AAA3", UnitPrice = 25m, ClassBudget = 4400m };
        var second = Stock() with { Ticker = "BBB3", UnitPrice = 40.23m, ClassBudget = 4400m };
        ContributionCandidate[] candidates = [first, second];
        var proposal = new AllocationProposal("Allocate", [new(first.CandidateKey, 1450m), new(second.CandidateKey, 2936.79m)],
            "Reforçar AAA3 e BBB3.", ["income"], "medium", ContributionIntelligenceAvailability.IntelligenceAvailable,
            new("test", "test", "test", "test", "test", DateTimeOffset.UtcNow));
        var valid = AllocationProposalValidator.Validate(proposal, 4400m, candidates);
        var review = new AllocationReview("Confirm", [], proposal.Reason, [], proposal.Availability, proposal.Metadata);
        var result = AllocationReviewResolver.Resolve(valid, review, 4400m, candidates);
        Assert.Equal("WholeUnits", ContributionFinancialContext.BalanceReason(4400m, candidates, proposal, review, result));
        Assert.Equal(13.21m, 4400m - result.FinalAllocations.Sum(a => a.Amount));
        Assert.Equal([1450m, 2936.79m], result.FinalAllocations.Select(a => a.Amount));
    }

    [Fact]
    public void Balance_uses_the_accepted_intent_and_the_actual_purchase_limits()
    {
        var stock = Stock() with { UnitPrice = 20 };
        var metadata = new ContributionIntelligenceMetadata("test", "test", "test", "test", "test", DateTimeOffset.UtcNow);
        var proposal = new AllocationProposal("Allocate", [new(stock.CandidateKey, 60)], "Reservar parte do aporte.",
            ["risk"], "medium", ContributionIntelligenceAvailability.IntelligenceAvailable, metadata) { PreserveCapital = true };
        var confirm = new AllocationReview("Confirm", [], proposal.Reason, [], proposal.Availability, metadata);
        string? Reason(ContributionCandidate asset, AllocationProposal initial, AllocationReview review)
        {
            var valid = AllocationProposalValidator.Validate(initial, 100, [asset]);
            var result = AllocationReviewResolver.Resolve(valid, review, 100, [asset]);
            return ContributionFinancialContext.BalanceReason(100, [asset], initial, review, result);
        }

        Assert.Equal("StrategicReserve", Reason(stock, proposal, confirm));
        var revise = confirm with { Decision = "Revise", Allocations = [new(stock.CandidateKey, 80)], Reason = "Reforçar TEST3." };
        Assert.Null(Reason(stock, proposal, revise));
        Assert.Equal("StrategicReserve", Reason(stock, proposal, revise with { Allocations = [new(stock.CandidateKey, 81)] }));
        var ordinary = proposal with { PreserveCapital = null, Reason = "Reforçar TEST3." };
        Assert.Null(Reason(stock, ordinary, confirm with { Reason = ordinary.Reason }));
        Assert.Equal("FinancialConstraint", Reason(stock with { ClassBudget = 70 }, ordinary, confirm));
        Assert.Equal("NoAction", Reason(stock, proposal, confirm with { Decision = "NoAction" }));
        var wait = ordinary with { DecisionType = "NoAction", Allocations = [] };
        Assert.Equal("FinancialConstraint", Reason(stock with { UnitPrice = 60 }, wait, confirm));
        Assert.Equal("WholeUnits", Reason(stock with { UnitPrice = 30 }, ordinary,
            revise with { Allocations = [new(stock.CandidateKey, 90)] }));
        Assert.Null(Reason(stock with { UnitPrice = null }, ordinary, confirm));
    }

    [Fact]
    public void Both_passes_share_strategy_and_observed_purchases_without_technical_or_inferred_preferences()
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var stock = Stock() with { AnalysisAt = at, RecentContributionCount = 2,
            RecentContributionAmount = 72, LastContributionAt = at.AddDays(-10),
            GeographicExposures = [new("BR", 100, "catalog", "technical-reference")],
            GeographicExposureCoverage = ExposureCoverage.Complete };
        var fund = Stock() with { AssetType = AssetType.Fii, AssetClass = AssetClass.Fii, Ticker = "TEST11",
            Sector = "Real Estate", FundType = FundType.Brick, CurrentClassWeight = 80, TargetClassWeight = 70 };
        var policy = InvestorPolicy.Current with { ObservedPurchases = new(3, 250) };
        ContributionCandidate[] candidates = [stock, fund];
        var proposal = ContributionIntelligencePrompt.BuildAllocationProposal(id, 100, candidates, [], policy);
        var review = ContributionIntelligencePrompt.BuildAllocationReview(id, 100, candidates, [], policy,
            CompositionProjectionEvaluator.Project(candidates, []));
        foreach (var prompt in new[] { proposal, review })
        {
            using var doc = JsonDocument.Parse(prompt[(prompt.LastIndexOf("\n{", StringComparison.Ordinal) + 1)..]);
            var root = doc.RootElement;
            var strategy = root.GetProperty("investorPolicy");
            Assert.Equal(policy.DescribeStrategy(), strategy.GetProperty("objective").GetString());
            Assert.Contains("renda passiva sustentável", prompt);
            Assert.Contains("crescimento patrimonial", prompt);
            Assert.Contains("Não deduza preferências", prompt);
            Assert.Equal(250, strategy.GetProperty("observedPurchases").GetProperty("medianPerActiveMonth").GetDecimal());
            Assert.False(root.TryGetProperty("portfolioId", out _));
            Assert.DoesNotContain("overallCoverage", prompt);
            Assert.DoesNotContain("technical-reference", prompt);
            var assets = root.GetProperty("eligibleCandidates");
            Assert.Equal(2, assets.GetArrayLength());
            Assert.Equal(2, assets[0].GetProperty("recentContributionCount").GetInt32());
            Assert.Equal("BR", assets[0].GetProperty("geographicExposures")[0].GetProperty("countryCode").GetString());
            Assert.False(assets[1].TryGetProperty("fundType", out _));
            Assert.False(assets[1].TryGetProperty("inferredFundType", out _));
            var classes = (root.TryGetProperty("portfolioState", out var portfolio) ? portfolio : root).GetProperty("classState");
            Assert.All(classes.EnumerateArray(), row => Assert.Equal(100, row.GetProperty("classBudget").GetDecimal()));
        }
        Assert.Null((policy with { Strategy = "unknown" }).DescribeStrategy());
        Assert.Equal("Receivables", Context(fund with { Sector = "Real Estate Receivables" }).GetProperty("inferredFundType").GetString());
        Assert.False(Context(stock with { LastContributionAt = at.AddDays(1) }).TryGetProperty("recentContributionCount", out _));
        Assert.False(Context(stock with { CandidateIntelligence = stock.CandidateIntelligence! with { UncertainRecentPurchases = true } })
            .TryGetProperty("recentContributionCount", out _));
    }

    [Fact]
    public void Both_passes_compare_opportunities_before_weights_and_keep_both_classes_without_valuation()
    {
        var stock = Stock(Row("NetIncome", 500)) with { UnitPrice = 10, PositionCost = new(10, 12) };
        var fund = Stock(Row("RecurringIncome", 100)) with
        {
            AssetClass = AssetClass.Fii, AssetType = AssetType.Fii, Ticker = "TEST11",
            CurrentClassWeight = 80, TargetClassWeight = 70, UnitPrice = 25
        };
        ContributionCandidate[] candidates = [stock, fund];
        var id = Guid.NewGuid();
        var proposal = ContributionIntelligencePrompt.BuildAllocationProposal(id, 100, candidates, []);
        var review = ContributionIntelligencePrompt.BuildAllocationReview(id, 100, candidates, [], InvestorPolicy.Current,
            CompositionProjectionEvaluator.Project(candidates, [new(stock.Identity, 100)]));
        foreach (var prompt in new[] { proposal, review })
        {
            Assert.Contains("Primeiro compare todos os elegíveis entre classes", prompt);
            var merits = prompt.IndexOf("atrativo econômico mais relevante", StringComparison.Ordinal);
            var risks = prompt.IndexOf("Confronte cada atrativo", StringComparison.Ordinal);
            Assert.True(merits >= 0 && merits < risks && risks < prompt.IndexOf("Só depois avalie o aporte", StringComparison.Ordinal));
            Assert.Contains("Clareza documental não prova superioridade econômica", prompt);
            Assert.Contains("mesmo peso a evidências e limitações equivalentes", prompt);
            Assert.Contains("apenas indicadores pertinentes à atividade", prompt);
            Assert.Contains("Em qualquer classe, sem valuation comparável", prompt);
            Assert.Contains("sobrepeso como risco de concentração", prompt);
            Assert.Contains("Abra com a decisão", prompt);
            Assert.Contains("parágrafos curtos", prompt);
            Assert.Contains("Preserve evidências independentes", prompt);
            Assert.Contains("Só depois avalie o aporte", prompt);
            Assert.Contains("preferência qualitativa", prompt);
            Assert.Contains("Falta de dados não prova equivalência econômica", prompt);
            Assert.Contains("exclusivamente patrimonial", prompt);
            Assert.DoesNotContain("Entre equivalentes prefira reduzir o desvio", prompt);
            using var doc = JsonDocument.Parse(prompt[(prompt.LastIndexOf("\n{", StringComparison.Ordinal) + 1)..]);
            var eligible = doc.RootElement.GetProperty("eligibleCandidates");
            Assert.Equal(2, eligible.GetArrayLength());
            Assert.Equal("NetIncome", eligible[0].GetProperty("financialContext").GetProperty("metrics")[0][0].GetString());
            Assert.Equal("RecurringIncome", eligible[1].GetProperty("financialContext").GetProperty("metrics")[0][0].GetString());
            Assert.Equal(10, eligible[0].GetProperty("unitPrice").GetDecimal());
            Assert.False(eligible[0].GetProperty("priceComparison").TryGetProperty("unitPrice", out _));
        }
        Assert.Contains("mérito da alternativa", proposal);
        Assert.Contains("melhor argumento econômico", review);
        Assert.Contains("principal fragilidade", review);
        Assert.Contains("Corrija assimetrias materiais", review);
        Assert.Contains("substituição integral por outra classe", review);
    }
}
