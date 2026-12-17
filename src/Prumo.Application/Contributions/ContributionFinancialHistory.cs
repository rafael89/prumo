using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public sealed record FinancialObservation(string Metric, DateOnly Date, decimal Value, FinancialPeriodType Period,
    string Unit, string? Currency, DateTimeOffset KnownAt, string Source);
public sealed record FinancialTrend(string Metric, DateOnly PreviousDate, DateOnly Date, decimal Previous, decimal Current,
    decimal? ChangePercent, string Unit, string? Currency, string Period, string Source, int Direction);
public sealed record RelativeMultiple(string Metric, DateOnly? Date, decimal Value, decimal? HistoricalMedian,
    int HistoricalMonths, decimal? PeerMedian, int Peers, string Source, DateOnly? NavDate = null);
public sealed record DistributionHistory(int Months, decimal? AnnualPerShare, decimal? YieldPercent, DateOnly? PriceDate);
public sealed record ContributionFinancialHistory(IReadOnlyList<FinancialTrend> Trends, IReadOnlyList<RelativeMultiple> Multiples,
    DistributionHistory? Distributions = null)
{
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
        var points = observations.Where(x => x.Date <= today && x.KnownAt <= asOf)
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

        DistributionHistory? distributions = null;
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
            var month = new DateOnly(today.Year, today.Month, 1);
            var payments = clean["DistributionPerShare"].Where(x => x.Date >= month.AddYears(-1) && x.Date < month
                    && x.Currency == "BRL" && x.Value > 0 && !(x.Date < lastCorporateAction))
                .GroupBy(x => (x.Date.Year, x.Date.Month)).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
            if (payments.Length > 0)
            {
                decimal? annual = payments.Length == 12 ? payments.Sum(x => x.Value) : null;
                var priced = validPrice && quote!.Point.Date >= payments.Max(x => x.Date);
                distributions = new(payments.Length, annual,
                    priced && annual.HasValue ? decimal.Round(annual.Value / quote!.Point.Value * 100, 2) : null,
                    priced ? quote!.Point.Date : null);
            }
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
        return new(trends, multiples, distributions);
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
