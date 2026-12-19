using System.Text.Json;
using Prumo.Application.Contributions;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class ContributionEvidenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 9, 30);
    private static MetricEvidence Fact(string name, decimal amount, string excerpt, FinancialPeriodType period = FinancialPeriodType.PointInTime)
        => new(name, amount, "currency", "BRL", Date, Date, period, null, Now, MetricEvidenceSourceType.Document, "document", excerpt, .95m);

    [Fact]
    public void Taee_separates_debt_and_preserves_original_evidence()
    {
        var net = Fact("TotalDebt", 15153000000, "Dívida Líquida 15.153 (em R$ MM)");
        var gross = Fact("TotalDebt", 13627800000, "Dívida Bruta da Companhia totalizou R$ 13.627,8 MM");
        var rows = MetricEvidenceResolver.ResolveFacts("TAEE11", [net, gross]).Metrics;
        Assert.Equal(gross.Value, rows.Single(x => x.Metric == "TotalDebt").Canonical!.Value);
        Assert.Equal(net.SourceReference, rows.Single(x => x.Metric == "NetDebt").Canonical!.SourceReference);
        Assert.All(rows, r => Assert.Equal(MetricEvidenceResolutionStatus.Resolved, r.Status));
        Assert.Equal("TotalDebt", net.Metric);
    }

    [Theory]
    [InlineData("LVBI11", "Equity", "PL na Data-Base HGLG11 R$ 7.799.558.815,19")]
    [InlineData("TAEE11", "Equity", "O capital social subscrito e integralizado da Companhia")]
    [InlineData("PETR4", "TotalDebt", "Limite de Dívida Bruta de US$ 75 bilhões")]
    [InlineData("PETR4", "Cash", "Caixa mínimo de US$ 6 bilhões")]
    [InlineData("XPIN11", "Revenue", "amortização parcial mediante entrega de cotas")]
    [InlineData("TEST11", "Revenue", "Receita por cota")]
    public void Unusable_evidence_is_retained_but_not_calculated(string ticker, string metric, string excerpt)
    {
        var row = Assert.Single(MetricEvidenceResolver.ResolveFacts(ticker, [Fact(metric, 10, excerpt)]).Metrics);
        Assert.Null(row.Canonical);
        Assert.Equal(excerpt, Assert.Single(row.Alternatives).SourceReference);
    }

    [Fact]
    public void Itsa_only_accepts_documented_rounding_and_preserves_real_disagreement()
    {
        var raw = Fact("Equity", 97982000000, "Patrimônio Líquido 97.982");
        var rounded = Fact("Equity", 98000000000, "Patrimônio Líquido R$ 98,0 bi");
        MetricEvidenceResolution Resolve(MetricEvidence other) => Assert.Single(MetricEvidenceResolver.ResolveFacts("ITSA4", [other, raw]).Metrics);
        Assert.Equal(raw.Value, Resolve(rounded).Canonical!.Value);
        Assert.Equal(MetricEvidenceResolutionStatus.Resolved, Resolve(rounded).Status);
        Assert.Equal(MetricEvidenceResolutionStatus.Conflict, Resolve(rounded with { SourceReference = "Patrimônio líquido" }).Status);
        Assert.Equal(MetricEvidenceResolutionStatus.Conflict, Resolve(rounded with { Value = 99000000000, SourceReference = "R$ 99,0 bi" }).Status);
    }

    [Fact]
    public void Egie_quarter_adjusted_and_accumulated_have_distinct_bases()
    {
        var rows = MetricEvidenceResolver.ResolveFacts("EGIE3", [
            Fact("NetIncome", 3465101000, "Lucro líquido consolidado acumulado 9 meses", FinancialPeriodType.Ttm),
            Fact("NetIncome", 716000000, "Lucro líquido ajustado", FinancialPeriodType.Quarterly),
            Fact("NetIncome", 711000000, "Lucro líquido", FinancialPeriodType.Quarterly)]).Metrics;
        Assert.Equal(3, rows.Count);
        Assert.Null(rows.Single(x => x.Metric.Contains("9M")).Canonical!.PeriodType);
        Assert.Equal(711000000, rows.Single(x => x.Metric == "NetIncome").Canonical!.Value);
        Assert.Equal("Liabilities", FinancialFactSemantics.Interpret("TRXF11", Fact("TotalDebt", 10, "TotalPassivo: 10")).Metric);
    }

    [Fact]
    public void Unconfirmed_ttm_does_not_hide_the_real_quarter()
    {
        var rows = MetricEvidenceResolver.ResolveFacts("TAEE11", [
            Fact("NetIncome", 763200000, "Lucro líquido regulatório fechou em R$ 763,2 MM", FinancialPeriodType.Ttm),
            Fact("NetIncome", 363800000, "Lucro líquido regulatório de R$ 363,8 MM no 3T26", FinancialPeriodType.Quarterly)]).Metrics;
        Assert.Equal(363800000m, rows.Single(r => r.Metric == "NetIncome.Regulatory").Canonical!.Value);
        Assert.Equal("UnconfirmedTtm", Assert.Single(rows.Single(r => r.Metric == "NetIncome").Alternatives).Exclusion);
    }

    [Fact]
    public void Eleven_months_keep_observed_income_without_annualizing_or_counting_duplicate_notices()
    {
        var items = Enumerable.Range(1, 11).Select(i => new FinancialObservation("DistributionPerShare",
            new DateOnly(2026, i, 10), i / 10m, FinancialPeriodType.PointInTime, "currency", "BRL", Now, "a")).ToArray();
        var result = ContributionFinancialHistoryCalculator.Calculate(AssetType.Fii,
            [..items, items[0] with { Source = "b" }, items[0] with { Metric = "Amortization", Value = 50 },
             items[0] with { Extraordinary = true, Date = new(2026, 10, 20) }], Now, 80);
        var income = result.Distributions!;
        Assert.Equal(11, income.Months);
        Assert.Equal(11, income.Payments);
        Assert.Equal(6.6m, income.ObservedPerShare);
        Assert.Equal(.6m, income.Mean);
        Assert.Equal(.6m, income.Median);
        Assert.Equal(1000m, income.LastVsFirstPercent);
        Assert.Null(income.AnnualPerShare);
        Assert.Null(income.IndicativeYieldPercent);
        Assert.True(Assert.Single(result.OtherDistributions).Extraordinary);
    }

    [Fact]
    public void Payments_keep_tax_basis_and_ignore_conflicting_values_and_future_notices()
    {
        var d = new FinancialObservation("Dividend", Date, 1, FinancialPeriodType.PointInTime, "currency", "BRL", Now, "a");
        var jcp = d with { Metric = "Jcp", Basis = "Net", Value = .85m };
        var history = ContributionFinancialHistoryCalculator.Calculate(AssetType.Stock,
            [d, jcp, d with { Value = 2 }, d with { Date = Date.AddMonths(-1), KnownAt = Now.AddDays(1) }], Now);
        var income = Assert.Single(history.Payments());
        Assert.Equal("Jcp", income.Kind);
        Assert.Equal("Net", income.Basis);
        Assert.Equal(.85m, income.ObservedPerShare);
        var indicative = new DistributionHistory(12, 12, null, null).WithIndicativePrice(100);
        Assert.Equal(12, indicative.IndicativeYieldPercent);
        Assert.Null(indicative.YieldPercent);
        Assert.Null(indicative.PriceDate);
    }
}
