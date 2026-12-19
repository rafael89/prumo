using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public sealed record FinancialObservation(string Metric, DateOnly Date, decimal Value, FinancialPeriodType Period,
    string Unit, string? Currency, DateTimeOffset KnownAt, string Source)
{
    public string Basis { get; init; } = "Unspecified";
    public bool Extraordinary { get; init; }
    public DateOnly? BaseDate { get; init; }
}
public sealed record FinancialTrend(string Metric, DateOnly PreviousDate, DateOnly Date, decimal Previous, decimal Current,
    decimal? ChangePercent, string Unit, string? Currency, string Period, string Source, int Direction);
public sealed record RelativeMultiple(string Metric, DateOnly? Date, decimal Value, decimal? HistoricalMedian,
    int HistoricalMonths, decimal? PeerMedian, int Peers, string Source, DateOnly? NavDate = null);
public sealed record DistributionHistory(int Months, decimal? AnnualPerShare, decimal? YieldPercent, DateOnly? PriceDate)
{
    public string Kind { get; init; } = "Income";
    public string Basis { get; init; } = "Unspecified";
    public bool Extraordinary { get; init; }
    public int Payments { get; init; }
    public DateOnly? First { get; init; }
    public DateOnly? Last { get; init; }
    public decimal? ObservedPerShare { get; init; }
    public decimal? Mean { get; init; }
    public decimal? Median { get; init; }
    public decimal? LastVsFirstPercent { get; init; }
    public decimal? ReferencePrice { get; init; }
    public decimal? IndicativeYieldPercent { get; init; }
    public string[] Sources { get; init; } = [];

    public DistributionHistory WithIndicativePrice(decimal? price) =>
        AnnualPerShare is > 0 && PriceDate == null && price > 0 && !Extraordinary
        ? this with { ReferencePrice = price, IndicativeYieldPercent = decimal.Round(AnnualPerShare.Value / price.Value * 100, 2) }
        : this;
}
public sealed record ContributionFinancialHistory(IReadOnlyList<FinancialTrend> Trends, IReadOnlyList<RelativeMultiple> Multiples,
    DistributionHistory? Distributions = null)
{
    public DistributionHistory[] OtherDistributions { get; init; } = [];
    public IEnumerable<DistributionHistory> Payments() => Distributions == null ? OtherDistributions : OtherDistributions.Prepend(Distributions);

    public sealed record IncomeImpact(string Kind, string Basis, int Months, decimal PerShare, decimal Total);

    public IncomeImpact[] HistoricalIncome(decimal amount, decimal? unitPrice)
    {
        if (unitPrice is not > 0 || amount <= 0 || amount % unitPrice.Value != 0) return [];
        var units = amount / unitPrice.Value;
        return Payments().Where(d => !d.Extraordinary && d.Months is > 0 and <= 12
                && (d.ObservedPerShare ?? d.AnnualPerShare) > 0)
            .Select(d =>
            {
                var value = d.ObservedPerShare ?? d.AnnualPerShare!.Value;
                return new IncomeImpact(d.Kind, d.Basis, d.Months, value, decimal.Round(units * value, 2));
            }).ToArray();
    }

    // Only corroborated trends affect ranking. A lower multiple alone cannot outweigh deterioration.
    public int TrendSignal => Trends.Where(t => t.Metric is not ("Cash" or "NetAssetValue")).Sum(t => t.Direction) switch
    {
        >= 2 => 1, <= -2 => -1, _ => 0
    };

    public int RelativeSignal
    {
        get
        {
            var comparisons = Multiples.Where(x => x.Date.HasValue)
                .SelectMany(x => new[] { x.HistoricalMedian, x.PeerMedian }.Where(m => m > 0)
                    .Select(m => x.Value < m * .95m ? 1 : x.Value > m * 1.05m ? -1 : 0)).ToArray();
            if (comparisons.Length < 2 || comparisons.Any(v => v != comparisons[0])) return 0;
            return comparisons[0];
        }
    }

    public decimal Adjustment => TrendSignal + (TrendSignal < 0 ? 0 : RelativeSignal * .25m);
}

public static class ContributionFinancialHistoryCalculator
{
    private static readonly string[] Ratios = ["PriceEarnings", "PriceBook", "EvEbitda"];

    public static ContributionFinancialHistory Calculate(AssetType type, IEnumerable<FinancialObservation> observations,
        DateTimeOffset asOf, decimal? positionPrice = null, DateOnly? lastCorporateAction = null)
    {
        var today = DateOnly.FromDateTime(asOf.UtcDateTime);
        var observed = observations.Where(x => x.Date <= today && x.KnownAt <= asOf).ToArray();
        var month = new DateOnly(today.Year, today.Month, 1);
        var payments = observed.Where(x => x.Metric is "DistributionPerShare" or "Dividend" or "Jcp"
                && x.Date >= month.AddYears(-1) && x.Date < month && x.Currency == "BRL" && x.Unit is "currency" or "value"
                && x.Value > 0 && !(x.Date < lastCorporateAction) && !(x.BaseDate < lastCorporateAction))
            .GroupBy(x => (x.Metric, Reference: x.BaseDate ?? x.Date, HasBase: x.BaseDate.HasValue))
            .Where(g => g.Select(x => x.Date).Distinct().Count() == 1)
            .SelectMany(g => g)
            .GroupBy(x => (x.Metric, x.Date))
            // Repeated notices count once. Conflicting amounts or tax bases cannot be summed safely.
            .Where(g => g.Select(x => (x.Value, x.Basis)).Distinct().Count() == 1)
            .Select(g => g.OrderByDescending(x => x.Extraordinary).ThenByDescending(x => x.KnownAt).First())
            .ToArray();
        var points = observed.Where(x => x.Metric is not ("Dividend" or "Jcp") &&
                (x.Metric != "DistributionPerShare" || !x.Extraordinary))
            .GroupBy(x => (x.Metric, x.Date, x.Period))
            .Select(g => new { Point = g.OrderByDescending(x => x.KnownAt).ThenBy(x => x.Source, StringComparer.Ordinal).First(),
                Conflict = g.Select(x => (x.Value, x.Unit, x.Currency)).Distinct().Skip(1).Any() })
            .OrderByDescending(x => x.Point.Date).ThenBy(x => x.Point.Period).ToArray();
        var clean = points.Where(x => !x.Conflict).Select(x => x.Point).ToLookup(x => x.Metric);
        var trends = new List<FinancialTrend>();
        var multiples = new List<RelativeMultiple>();
        bool Fresh(FinancialObservation x) => CandidateFreshnessPolicy.Evaluate(x.Metric, x.Date, x.Date,
            x.Period, x.KnownAt, asOf) == MetricApplicability.Available;

        foreach (var group in points.GroupBy(x => x.Point.Metric).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var current = group.First().Point;
            if (group.First().Conflict || !Fresh(current)) continue;
            if (Ratios.Contains(current.Metric))
            {
                if (type == AssetType.Stock && current.Value > 0)
                    multiples.Add(CompareHistory(current, clean[current.Metric]));
                continue;
            }
            if (current.Metric == "Close" || type is not (AssetType.Stock or AssetType.Fii)) continue;
            var months = type == AssetType.Fii ? 3 : 12;
            var previous = clean[current.Metric].FirstOrDefault(x => x.Period == current.Period
                && x.Unit == current.Unit && x.Currency == current.Currency
                && x.Date.Year * 12 + x.Date.Month == current.Date.Year * 12 + current.Date.Month - months);
            if (previous is null || (current.Metric is "NAVPerShare" or "DistributionPerShare" && previous.Date < lastCorporateAction)) continue;
            var change = previous.Value == 0 ? (decimal?)null :
                decimal.Round((current.Value - previous.Value) / Math.Abs(previous.Value) * 100, 2);
            var direction = change.HasValue && Math.Abs(change.Value) >= 5 ? Math.Sign(change.Value) : 0;
            if (current.Metric == "TotalDebt") direction *= -1;
            trends.Add(new(current.Metric, previous.Date, current.Date, previous.Value, current.Value, change,
                current.Unit, current.Currency, current.Period.ToString(), current.Source, direction));
        }

        var close = points.FirstOrDefault(x => x.Point.Metric == "Close");
        var reference = close is { Conflict: false, Point.Currency: "BRL", Point.Value: > 0 }
            && today.DayNumber - close.Point.Date.DayNumber <= 35 && !(close.Point.Date < lastCorporateAction) ? close.Point : null;
        var summaries = payments.GroupBy(x => (x.Metric, x.Basis, x.Extraordinary)).Select(g =>
        {
            var entries = g.OrderBy(x => x.Date).ToArray();
            var amounts = entries.Select(x => x.Value).Order().ToArray();
            var n = amounts.Length;
            var months = entries.Select(x => (x.Date.Year, x.Date.Month)).Distinct().Count();
            var total = amounts.Sum();
            var annual = months == 12 && !g.Key.Extraordinary ? total : (decimal?)null;
            var price = reference?.Date >= entries[^1].Date ? reference : null;
            var summary = new DistributionHistory(months, annual,
                price != null && annual.HasValue ? decimal.Round(annual.Value / price.Value * 100, 2) : null, price?.Date)
            {
                Kind = g.Key.Metric == "DistributionPerShare" ? "Income" : g.Key.Metric,
                Basis = g.Key.Basis, Extraordinary = g.Key.Extraordinary, Payments = n,
                First = entries[0].Date, Last = entries[^1].Date, ObservedPerShare = total,
                Mean = decimal.Round(total / n, 8), Median = (amounts[(n - 1) / 2] + amounts[n / 2]) / 2,
                LastVsFirstPercent = n > 1 ? decimal.Round((entries[^1].Value / entries[0].Value - 1) * 100, 2) : null,
                ReferencePrice = price?.Value, Sources = entries.Select(x => x.Source).Distinct().ToArray()
            };
            return close == null ? summary.WithIndicativePrice(positionPrice) : summary;
        }).ToArray();
        var distributions = summaries.FirstOrDefault(x => x.Kind == "Income" && !x.Extraordinary);
        if (type == AssetType.Fii)
        {
            var nav = clean["NAVPerShare"].Where(x => x.Value > 0 && x.Currency == "BRL"
                && !(x.Date < lastCorporateAction)).ToArray();
            var prices = clean["Close"].Where(x => x.Value > 0 && x.Currency == "BRL").ToArray();
            var history = new List<FinancialObservation>();
            foreach (var price in prices)
            {
                // Do not combine a historical close with a statement that was not yet known.
                var book = nav.FirstOrDefault(n => n.Date <= price.Date && DateOnly.FromDateTime(n.KnownAt.UtcDateTime) <= price.Date
                    && price.Date.DayNumber - n.Date.DayNumber <= 120);
                if (book is not null) history.Add(price with { Metric = "PriceBook", Value = price.Value / book.Value });
            }
            var last = points.FirstOrDefault(x => x.Point.Metric == "NAVPerShare");
            var quote = points.FirstOrDefault(x => x.Point.Metric == "Close");
            var validPrice = quote is { Conflict: false } && quote.Point.Currency == "BRL"
                && today.DayNumber - quote.Point.Date.DayNumber <= 35 && quote.Point.Value > 0 && !(quote.Point.Date < lastCorporateAction);
            if (last is { Conflict: false } && nav.FirstOrDefault() == last.Point && Fresh(last.Point))
            {
                var dated = validPrice && quote!.Point.Date >= last.Point.Date;
                var price = dated ? quote!.Point.Value : quote is null ? positionPrice : null;
                if (price > 0)
                {
                    var ratio = last.Point with { Metric = "PriceBook", Value = price.Value / last.Point.Value,
                        Date = dated ? quote!.Point.Date : today, Source = dated ? "LocalPriceAndCvm" : "UndatedPositionAndCvm" };
                    multiples.Add(CompareHistory(ratio, history) with { Date = dated ? ratio.Date : null, NavDate = last.Point.Date });
                }
            }
        }
        return new(trends, multiples, distributions) { OtherDistributions = summaries.Where(x => x != distributions).ToArray() };
    }

    private static RelativeMultiple CompareHistory(FinancialObservation current, IEnumerable<FinancialObservation> series)
    {
        var months = series.Where(x => x.Value > 0 && x.Date >= current.Date.AddYears(-3)
                && x.Date < new DateOnly(current.Date.Year, current.Date.Month, 1))
            .GroupBy(x => (x.Date.Year, x.Date.Month)).Select(g => g.MaxBy(x => x.Date)!.Value).ToArray();
        return new(current.Metric, current.Date, decimal.Round(current.Value, 4), months.Length >= 3 ? Median(months) : null,
            months.Length, null, 0, current.Source);
    }

    public static ContributionCandidate[] ComparePeers(IReadOnlyList<ContributionCandidate> candidates)
    {
        var peers = candidates.Where(x => x.CandidateIntelligence?.History is not null && x.SectorCategory.HasValue && x.SectorCategory != EconomicSector.Other
                && (x.AssetType == AssetType.Stock || x.AssetType == AssetType.Fii && x.FundType != FundType.Unknown))
            .ToLookup(x => (x.AssetClass, x.AssetType, x.SectorCategory, x.FundType));
        return candidates.Select(candidate =>
        {
            if (candidate.CandidateIntelligence?.History is not { } history) return candidate;
            var cohort = peers[(candidate.AssetClass, candidate.AssetType, candidate.SectorCategory, candidate.FundType)];
            var ratios = history.Multiples.Select(m =>
            {
                if (!m.Date.HasValue) return m;
                var values = cohort.Where(x => x.CandidateKey != candidate.CandidateKey)
                    .SelectMany(x => x.CandidateIntelligence!.History!.Multiples)
                    .Where(x => x.Metric == m.Metric && x.Date.HasValue && Math.Abs(x.Date.Value.DayNumber - m.Date.Value.DayNumber) <= 35)
                    .Select(x => x.Value).ToArray();
                return m with { PeerMedian = values.Length >= 2 ? Median(values) : null, Peers = values.Length };
            }).ToArray();
            return candidate with { CandidateIntelligence = candidate.CandidateIntelligence with { History = history with { Multiples = ratios } } };
        }).ToArray();
    }

    public static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.Order().ToArray();
        return decimal.Round((sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2, 4);
    }
}
