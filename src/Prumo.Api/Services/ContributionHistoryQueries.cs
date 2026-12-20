using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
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
        var assetIds = eligible.Select(c => c.AssetId).ToArray();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = today.AddYears(-3).AddMonths(-4);
        var series = eligible.ToDictionary(x => x.AssetId, _ => new List<FinancialObservation>());
        var supplemental = eligible.ToDictionary(x => x.AssetId, _ => new List<FinancialObservation>());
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
                .Select(x => new { x.AssetId, x.Metric, x.ReferencePeriod, x.Value, x.PeriodType, x.Unit, x.Currency, x.ExtractedAt, x.Evidence })
                .ToListAsync(ct);
            foreach (var f in facts)
            {
                var fact = FinancialFactSemantics.Interpret(assets[f.AssetId].Ticker, new(f.Metric.ToString(), f.Value,
                    f.Unit, f.Currency, f.ReferencePeriod, f.ReferencePeriod, f.PeriodType, null, f.ExtractedAt,
                    MetricEvidenceSourceType.Document, null, f.Evidence, null));
                if (fact.Exclusion != null || fact.PeriodType is not { } period) continue;
                // Keep the full semantic key. Accumulated periods with no exact period type stay out.
                var target = fact.Metric == f.Metric.ToString() ? series : supplemental;
                target[f.AssetId].Add(new(fact.Metric, f.ReferencePeriod, f.Value, period, f.Unit, f.Currency, f.ExtractedAt, "Document"));
            }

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

        if (assetIds.Length > 0)
        {
            actions = await db.AssetCorporateActions.AsNoTracking().Where(x => assetIds.Contains(x.AssetId) && x.EffectiveDate <= today)
                .GroupBy(x => x.AssetId).Select(g => new { Id = g.Key, Date = g.Max(x => x.EffectiveDate) })
                .ToDictionaryAsync(x => x.Id, x => x.Date, ct);
            var prices = await db.AssetPrices.AsNoTracking().Where(x => assetIds.Contains(x.AssetId) && x.Currency == "BRL"
                    && x.PriceDate >= from && x.PriceDate <= today && x.FetchedAt <= now)
                .Select(x => new { x.AssetId, x.PriceDate, x.Close, x.FetchedAt }).ToListAsync(ct);
            foreach (var price in prices)
                series[price.AssetId].Add(new("Close", price.PriceDate, price.Close, FinancialPeriodType.PointInTime,
                    "currency", "BRL", price.FetchedAt, "LocalPrice"));

            var notices = await db.Documents.AsNoTracking().Where(x => assetIds.Contains(x.AssetId)
                    && x.PublishedAt <= now && x.PublishedAt >= now.AddMonths(-16))
                .Select(x => new { x.Id, x.AssetId, x.SourceCategory, x.SourceType, x.SourceSpecies, x.PublishedAt,
                    Analysis = db.DocumentAnalyses.Where(a => a.DocumentId == x.Id && a.CreatedAt <= now)
                        .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Select(a => new { a.Id, a.Summary }).FirstOrDefault() })
                .ToListAsync(ct);
            var analysisIds = notices.Where(x => x.Analysis != null).Select(x => x.Analysis!.Id).ToArray();
            var events = await db.InvestmentEvents.AsNoTracking()
                .Where(e => analysisIds.Contains(e.DocumentAnalysisId) && e.CreatedAt <= now && (e.OccurredAt == null || e.OccurredAt <= now)
                    && e.EventType == InvestmentEventType.Distribution && e.AffectedAssets.Any(a => a.Id == e.DocumentAnalysis!.Document!.AssetId))
                .Select(e => new { e.DocumentAnalysisId, e.Summary, e.Facts }).ToListAsync(ct);
            var factsByAnalysis = events.ToLookup(e => e.DocumentAnalysisId);
            foreach (var doc in notices)
            {
                if (doc.Analysis is not { } analysis) continue;
                var summary = analysis.Summary;
                var ticker = assets[doc.AssetId].Ticker;
                bool Unsafe(string text) => Regex.IsMatch(text, @"(?i)amortiza|restitui|devolução de capital|cancelad|suspens|não haverá|US\$")
                    || Regex.Matches(text, @"\b[A-Z]{4}\d{1,2}\b").Any(m => !m.Value.Equals(ticker, StringComparison.OrdinalIgnoreCase));
                if (Unsafe(summary)) continue;
                static bool Extraordinary(string text) => Regex.IsMatch(text, @"(?i)extraordin|não recorrente|especial\b");
                var extra = Extraordinary(summary);
                void AddPayment(string kind, DateOnly date, decimal value, DateOnly? basisDate, string basis, bool fromEvent = false)
                {
                    if (fromEvent && date > DateOnly.FromDateTime(doc.PublishedAt.UtcDateTime)) return;
                    if (date <= today && !(basisDate > date) && value > 0)
                        (fromEvent ? supplemental : series)[doc.AssetId].Add(new(kind, date, value, FinancialPeriodType.PointInTime, "currency", "BRL",
                            doc.PublishedAt, doc.Id.ToString()) { Basis = basis, Extraordinary = extra, BaseDate = basisDate });
                }
                var before = series[doc.AssetId].Count;
                if (funds.ContainsKey(doc.AssetId))
                {
                    if (FiiDistributionNoticeParser.IsNotice(doc.SourceCategory, doc.SourceType)
                        && FiiDistributionNoticeParser.Parse("", ticker, summary) is { } notice)
                        AddPayment("DistributionPerShare", notice.PaymentDate, notice.AmountPerUnit, notice.BaseDate, "Unspecified");
                }
                else if (summary.Contains("dividendo", StringComparison.OrdinalIgnoreCase)
                    || summary.Contains("JCP", StringComparison.OrdinalIgnoreCase) || summary.Contains("capital próprio", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var notice in StockDividendNoticeParser.ParseAll(summary, ticker))
                        AddPayment(notice.Type.ToString(), notice.PaymentDate, notice.AmountPerShare, notice.BaseDate, notice.AmountBasis.ToString());
                }

                // Fallback only. Never assemble an amount and a date from different statements.
                if (series[doc.AssetId].Count != before) continue;
                foreach (var evt in factsByAnalysis[analysis.Id])
                {
                    var evidence = string.Join(" ", evt.Facts.Prepend(evt.Summary).Prepend(summary));
                    if (Unsafe(evidence) || Regex.IsMatch(evidence, @"(?i)previst|programad|serão|será|propost|a (?:ser|serem) pag|não (?!recorrente)|adiad|USD|EUR")
                        || Regex.Matches(evidence, @"(?i)\b[A-Z][A-Z0-9]{3}\d{1,2}\b").Any(m => !m.Value.Equals(ticker, StringComparison.OrdinalIgnoreCase))) continue;
                    var amounts = evt.Facts.Where(f => f.Contains("R$", StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (amounts is not [var fact] || !Regex.IsMatch(fact, @"(?i)\b(?:pag[oa]s?|pagamento (?:realizado|efetuado))\b")) continue;
                    extra = Extraordinary(evidence);
                    if (funds.ContainsKey(doc.AssetId))
                    {
                        if (FiiDistributionNoticeParser.IsNotice(doc.SourceCategory, doc.SourceType)
                            && fact.Contains("rendimento", StringComparison.OrdinalIgnoreCase)
                            && FiiDistributionNoticeParser.ParseAnalysisSummary(fact) is { } payment)
                            AddPayment("DistributionPerShare", payment.PaymentDate, payment.AmountPerUnit, payment.BaseDate, "Unspecified", true);
                    }
                    else
                    {
                        var isNotice = DocumentClassificationPolicy.IsShareholderNotice(doc.SourceCategory, doc.SourceType, doc.SourceSpecies);
                        foreach (var payment in DividendForecastCalculator.ParseStockNotices(fact, ticker, isNotice))
                            AddPayment(payment.Type.ToString(), payment.PaymentDate, payment.AmountPerShare,
                                payment.BaseDate, payment.AmountBasis.ToString(), true);
                    }
                }
            }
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
            var intel = c.CandidateIntelligence with { History = history };
            var extra = supplemental[c.AssetId];
            if (extra.Count > 0)
            {
                var hasPayments = extra.Any(x => x.Metric is "DistributionPerShare" or "Dividend" or "Jcp");
                if (hasPayments)
                    extra.AddRange(items.Where(x => x.Metric is "Close" or "DistributionPerShare" or "Dividend" or "Jcp"));
                var context = ContributionFinancialHistoryCalculator.Calculate(c.AssetType, extra, now, c.UnitPrice,
                    actions.TryGetValue(c.AssetId, out var actionDate) ? actionDate : null);
                intel = intel with
                {
                    QualifiedTrends = context.Trends.Where(t => t.Metric != "DistributionPerShare").ToArray(),
                    DocumentedPayments = hasPayments ? context.Payments().ToArray() : null
                };
            }
            return c with { CandidateIntelligence = intel };
        }).ToArray());
    }
}
