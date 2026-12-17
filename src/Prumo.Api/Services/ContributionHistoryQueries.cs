using Microsoft.EntityFrameworkCore;
using Prumo.Application.Contributions;
using Prumo.Application.Documents;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Api.Services;

internal static class ContributionHistoryQueries
{
    public static async Task<ContributionCandidate[]> EnrichAsync(PrumoDbContext db, ContributionCandidate[] candidates,
        IReadOnlyDictionary<Guid, Asset> assets, DateTimeOffset now, CancellationToken ct)
    {
        var eligible = candidates.Where(c => !c.HasBlock && c.ClassBudget > 0 && c.AssetType is AssetType.Stock or AssetType.Fii).ToArray();
        var stocks = eligible.Where(c => c.AssetType == AssetType.Stock).Select(c => c.AssetId).ToArray();
        var funds = eligible.Where(c => c.AssetType == AssetType.Fii).ToDictionary(c => c.AssetId, c => c.Ticker);
        var fundIds = funds.Keys.ToArray();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = today.AddYears(-3).AddMonths(-4);
        var series = eligible.ToDictionary(x => x.AssetId, _ => new List<FinancialObservation>());
        var actions = new Dictionary<Guid, DateOnly>();
        if (stocks.Length > 0)
        {
            var statements = await db.AssetFundamentalSnapshots.AsNoTracking()
                .Where(x => stocks.Contains(x.AssetId) && x.ReferenceDate >= from && x.ReferenceDate <= today && x.ObservedAt <= now)
                .ToListAsync(ct);
            foreach (var s in statements)
            {
                void Add(string metric, decimal? value, string unit = "value")
                {
                    if (value.HasValue) series[s.AssetId].Add(new(metric, s.ReferenceDate, value.Value, s.PeriodType, unit, null, s.ObservedAt, "Statement"));
                }
                Add("Revenue", s.Revenue);
                Add("NetIncome", s.NetIncome);
                Add("Equity", s.Equity);
                Add("TotalDebt", s.TotalDebt);
                Add("Cash", s.Cash);
                Add("Ebitda", s.Ebitda);
                Add("Roe", s.Roe, "ratio");
                Add("Roic", s.Roic, "ratio");
                Add("NetMargin", s.NetMargin, "ratio");
            }
            var facts = await db.DocumentFinancialFacts.AsNoTracking()
                .Where(x => stocks.Contains(x.AssetId) && x.ReferencePeriod >= from && x.ReferencePeriod <= today
                    && x.ExtractedAt <= now && x.Document!.PublishedAt <= now)
                .Select(x => new { x.AssetId, x.Metric, x.ReferencePeriod, x.Value, x.PeriodType, x.Unit, x.Currency, x.ExtractedAt })
                .ToListAsync(ct);
            foreach (var f in facts)
                series[f.AssetId].Add(new(f.Metric.ToString(), f.ReferencePeriod, f.Value, f.PeriodType, f.Unit, f.Currency, f.ExtractedAt, "Document"));

            var ratios = await db.AssetValuationSnapshots.AsNoTracking()
                .Where(x => stocks.Contains(x.AssetId) && x.ReferenceDate >= from && x.ReferenceDate <= today && x.ObservedAt <= now)
                .ToListAsync(ct);
            foreach (var s in ratios)
            {
                void Add(string metric, decimal? value)
                {
                    if (value.HasValue) series[s.AssetId].Add(new(metric, s.ReferenceDate, value.Value,
                        FinancialPeriodType.PointInTime, "multiple", null, s.ObservedAt, "Valuation"));
                }
                Add("PriceEarnings", s.PriceEarnings);
                Add("PriceBook", s.PriceBook);
                Add("EvEbitda", s.EvEbitda);
            }
        }

        if (fundIds.Length > 0)
        {
            actions = await db.AssetCorporateActions.AsNoTracking().Where(x => fundIds.Contains(x.AssetId) && x.EffectiveDate <= today)
                .GroupBy(x => x.AssetId).Select(g => new { Id = g.Key, Date = g.Max(x => x.EffectiveDate) })
                .ToDictionaryAsync(x => x.Id, x => x.Date, ct);
            var prices = await db.AssetPrices.AsNoTracking().Where(x => fundIds.Contains(x.AssetId) && x.Currency == "BRL"
                    && x.PriceDate >= from && x.PriceDate <= today && x.FetchedAt <= now)
                .Select(x => new { x.AssetId, x.PriceDate, x.Close, x.FetchedAt }).ToListAsync(ct);
            foreach (var price in prices)
                series[price.AssetId].Add(new("Close", price.PriceDate, price.Close, FinancialPeriodType.PointInTime,
                    "currency", "BRL", price.FetchedAt, "LocalPrice"));

            var notices = await db.Documents.AsNoTracking().Where(x => fundIds.Contains(x.AssetId)
                    && x.PublishedAt <= now && x.PublishedAt >= now.AddMonths(-16))
                .Select(x => new { x.AssetId, x.SourceCategory, x.SourceType, x.PublishedAt,
                    Summary = db.DocumentAnalyses.Where(a => a.DocumentId == x.Id && a.CreatedAt <= now)
                        .OrderByDescending(a => a.CreatedAt).Select(a => a.Summary).FirstOrDefault() })
                .ToListAsync(ct);
            var payments = notices.Where(x => x.Summary != null && !x.Summary.Contains("amortiza", StringComparison.OrdinalIgnoreCase)
                    && FiiDistributionNoticeParser.IsNotice(x.SourceCategory, x.SourceType))
                .Select(x => new { x.AssetId, x.PublishedAt, Notice = FiiDistributionNoticeParser.Parse("", funds[x.AssetId], x.Summary) })
                .Where(x => x.Notice is not null && x.Notice.PaymentDate <= today)
                .GroupBy(x => (x.AssetId, x.Notice!.PaymentDate.Year, x.Notice.PaymentDate.Month))
                .SelectMany(g => g.Where(x => x.PublishedAt == g.Max(a => a.PublishedAt)));
            foreach (var p in payments)
                series[p.AssetId].Add(new("DistributionPerShare", p.Notice!.PaymentDate, p.Notice.AmountPerUnit,
                    FinancialPeriodType.PointInTime, "currency", "BRL", p.PublishedAt, "FNet"));
        }

        foreach (var c in eligible.Where(x => x.AssetType == AssetType.Fii))
        {
            // Reuse the existing official observations, including revisions that clear a field.
            var observations = assets[c.AssetId].CvmFiiMonthlyObservations
                .Where(x => x.ReferenceDate >= from && x.ReferenceDate <= today && x.ObservedAt <= now)
                .GroupBy(x => (Dataset: x.SourceReference.Split('#')[0], x.FundClassCnpj, x.ReferenceDate))
                .SelectMany(g => g.Where(x => x.SourceVersion == g.Max(y => y.SourceVersion)));
            foreach (var item in observations)
            {
                void Add(string metric, decimal? value)
                {
                    if (value.HasValue) series[c.AssetId].Add(new(metric, item.ReferenceDate, value.Value, FinancialPeriodType.PointInTime,
                        "currency", "BRL", item.ObservedAt, "CVM"));
                }
                Add("NAVPerShare", item.NavPerShare);
                Add("NetAssetValue", item.NetAssetValue);
                Add("Cash", item.Cash);
            }
        }

        return ContributionFinancialHistoryCalculator.ComparePeers(candidates.Select(c =>
        {
            if (!series.TryGetValue(c.AssetId, out var items) || c.CandidateIntelligence is null) return c;
            var history = ContributionFinancialHistoryCalculator.Calculate(c.AssetType, items, now, c.HasPosition ? c.UnitPrice : null,
                actions.TryGetValue(c.AssetId, out var date) ? date : null);
            return c with { CandidateIntelligence = c.CandidateIntelligence with { History = history } };
        }).ToArray());
    }
}
