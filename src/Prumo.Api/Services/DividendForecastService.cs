using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Prumo.Application.Abstractions;
using Prumo.Application.Documents;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Api.Services;

public sealed class DividendForecastService(PrumoDbContext db, IFileStorage? storage = null, IPdfTextExtractor? extractor = null,
    [FromKeyedServices(nameof(DividendForecastService))] IMemoryCache? cache = null)
{
    public async Task<DividendForecastResponse?> GetAsync(Guid portfolioId, CancellationToken ct, DateOnly? selectedMonth = null)
    {
        var now = DateTimeOffset.UtcNow;
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        var referenceMonth = selectedMonth is { } month
            ? new DateOnly(month.Year, month.Month, 1)
            : new DateOnly(localNow.Year, localNow.Month, 1);
        var startDateTime = referenceMonth.ToDateTime(TimeOnly.MinValue);
        var endDateTime = referenceMonth.AddMonths(1).ToDateTime(TimeOnly.MinValue);
        // Preserve the Sao Paulo month boundaries while sending UTC parameters to PostgreSQL.
        var monthStart = new DateTimeOffset(startDateTime, timeZone.GetUtcOffset(startDateTime)).ToUniversalTime();
        var monthEnd = new DateTimeOffset(endDateTime, timeZone.GetUtcOffset(endDateTime)).ToUniversalTime();
        var positions = await db.PortfolioPositions.AsNoTracking().Include(x => x.Asset)
            .Where(x => x.PortfolioId == portfolioId).ToListAsync(ct);
        if (positions.Count == 0)
            return await db.Portfolios.AnyAsync(x => x.Id == portfolioId, ct)
                ? new DividendForecastResponse(0m, [], now, referenceMonth) : null;
        var distributionPositions = positions.Where(x => x.Asset?.AssetClass is AssetClass.Fii or AssetClass.BrazilianStock)
            .ToDictionary(x => x.AssetId);
        var distributionAssetIds = distributionPositions.Keys.ToArray();
        var stockIds = distributionPositions.Values.Where(x => x.Asset!.AssetClass == AssetClass.BrazilianStock).Select(x => x.AssetId).ToHashSet();
        var flows = await db.PortfolioCashFlows.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && x.Type == PortfolioCashFlowType.Income
                && x.OccurredAt >= monthStart && x.OccurredAt < monthEnd && x.OccurredAt <= now)
            .Select(x => new { x.AssetId, x.OccurredAt, x.Amount }).ToListAsync(ct);
        var assetsWithIncome = flows.Select(x => x.AssetId).ToHashSet();
        var items = positions.Where(x => x.Asset is not null).ToDictionary(x => x.AssetId,
            x => new DividendForecastItem(x.AssetId, x.Asset!.Ticker, null, "Sem pagamento informado neste mês", null, null));
        var stockItems = new List<DividendForecastItem>();
        if (distributionAssetIds.Length > 0)
        {
            // Project only payment evidence. Loading the full analysis would bring every raw AI response into memory.
            var eventsByAsset = await db.InvestmentEvents.AsNoTracking()
                .Where(x => x.CreatedAt <= now && x.DocumentAnalysis!.Document!.PublishedAt <= now
                    && !db.DocumentAnalyses.Any(other => other.DocumentId == x.DocumentAnalysis!.DocumentId && other.CreatedAt > x.DocumentAnalysis.CreatedAt))
                .SelectMany(x => x.AffectedAssets.Where(a => stockIds.Contains(a.Id)
                        || (x.EventType == InvestmentEventType.Distribution && distributionAssetIds.Contains(a.Id))),
                    (x, a) => new DistributionEvent(a.Id, x.EventType, x.CreatedAt, x.Summary, x.Facts, x.DocumentAnalysis!.Document!))
                .AsAsyncEnumerable()
                .Where(x => !stockIds.Contains(x.AssetId) || x.IsStockEvidence())
                .ToLookupAsync(x => x.AssetId, cancellationToken: ct);
            var documents = await db.Documents.AsNoTracking()
                .Where(x => distributionAssetIds.Contains(x.AssetId) && x.PublishedAt <= now)
                .OrderByDescending(x => x.PublishedAt).ThenByDescending(x => x.DiscoveredAt).ThenByDescending(x => x.Id)
                .AsAsyncEnumerable()
                .Where(x => DocumentClassificationPolicy.MayReportDistribution(
                    distributionPositions[x.AssetId].Asset!.AssetClass, x.DocumentType, x.SourceCategory, x.SourceType, x.SourceSpecies))
                .ToLookupAsync(x => x.AssetId, cancellationToken: ct);
            var noticeIds = documents.SelectMany(group => group).Select(x => x.Id).ToArray();
            var noticeSummaries = noticeIds.Length == 0 ? new Dictionary<Guid, string?>() : await db.Documents.AsNoTracking()
                .Where(x => noticeIds.Contains(x.Id))
                .Select(x => new { x.Id, Analysis = db.DocumentAnalyses.Where(a => a.DocumentId == x.Id)
                    .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Select(a => a.Summary).FirstOrDefault() })
                .ToDictionaryAsync(x => x.Id, x => x.Analysis, ct);
            var funds = new ConcurrentDictionary<Guid, FundPayment>();
            var stocks = new ConcurrentDictionary<Guid, List<StockDistributionEvidence>>();
            // Each asset keeps publication order while independent document reads run concurrently.
            await Parallel.ForEachAsync(distributionPositions.Values,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (position, token) =>
            {
                var assetDocuments = documents[position.AssetId];
                var events = eventsByAsset[position.AssetId];
                var ticker = position.Asset!.Ticker;
                if (position.Asset.AssetClass == AssetClass.Fii)
                {
                    foreach (var document in assetDocuments)
                    {
                        var parsed = await ReadDocumentAsync(document, (document.FileHash, ticker),
                            text => FiiDistributionNoticeParser.ParseDocument(text ?? "", ticker), token);
                        var notice = parsed.Resolve(noticeSummaries.GetValueOrDefault(document.Id));
                        if (notice is null || !SameMonth(notice.PaymentDate, referenceMonth)) continue;
                        funds[position.AssetId] = new(notice, document, FromNotice: true);
                        return;
                    }
                    if (DividendForecastCalculator.FindFiiPayment(events, referenceMonth) is { } payment)
                        funds[position.AssetId] = payment;
                    return;
                }

                var evidence = DividendForecastCalculator.ReadStockEvidence(events, ticker).ToList();
                foreach (var document in assetDocuments)
                {
                    var isNotice = DocumentClassificationPolicy.IsShareholderNotice(document.SourceCategory, document.SourceType, document.SourceSpecies);
                    var cacheKey = (document.FileHash, ticker, isNotice);
                    var original = await ReadDocumentAsync(document, cacheKey,
                        text => text is null ? [] : DividendForecastCalculator.ParseStockNotices(text, ticker, isNotice), token);
                    if (original.Count > 0)
                        evidence.RemoveAll(x => x.Document.Id == document.Id);
                    else if (!evidence.Any(x => x.Document.Id == document.Id) && noticeSummaries.GetValueOrDefault(document.Id) is { } summary)
                        original = DividendForecastCalculator.ParseStockNotices(summary, ticker, isNotice);
                    evidence.AddRange(DividendForecastCalculator.ToStockEvidence(original, document, isNotice));
                }
                stocks[position.AssetId] = evidence.Where(x => SameMonth(x.Notice.PaymentDate, referenceMonth)).ToList();
            });

            var dates = funds.Select(x => (x.Key, x.Value.Notice.BaseDate))
                .Concat(stocks.SelectMany(x => x.Value.Select(e => (x.Key, e.Notice.BaseDate))))
                .Where(x => x.BaseDate.HasValue).Select(x => (x.Key, x.BaseDate!.Value)).Distinct().ToArray();
            var quantities = await ReadQuantitiesAsync(portfolioId, dates, monthEnd, timeZone, ct);
            decimal? QuantityOn(PortfolioPosition position, DateOnly? baseDate)
            {
                if (baseDate is not { } date) return position.Quantity;
                if (quantities.TryGetValue((position.AssetId, date), out var quantity)) return quantity;
                // An estimate must not replace income already recorded for the month.
                return stockIds.Contains(position.AssetId) && position.Quantity > 0 && !assetsWithIncome.Contains(position.AssetId)
                    ? position.Quantity : null;
            }

            foreach (var (assetId, payment) in funds)
            {
                var position = distributionPositions[assetId];
                var quantity = QuantityOn(position, payment.Notice.BaseDate);
                if (payment.ToItem(position, quantity) is { } item) items[assetId] = item;
            }
            foreach (var (assetId, evidence) in stocks)
            {
                var payments = DividendForecastCalculator.BuildStockItems(distributionPositions[assetId], evidence, referenceMonth, QuantityOn);
                stockItems.AddRange(payments);
                if (payments.Count > 0) items[assetId] = payments[0];
            }
        }
        var stockPaymentsByAsset = stockItems.ToLookup(x => x.AssetId);
        foreach (var position in positions.Where(x => x.Asset is not null))
        {
            var item = items[position.AssetId];
            if (stockPaymentsByAsset[position.AssetId].Any(x => x.EstimatedMonthlyAmount.HasValue)
                || (item.EstimatedMonthlyAmount.HasValue && item.PaymentDate is { } paymentDate && SameMonth(paymentDate, referenceMonth))) continue;
            var received = flows.Where(x => x.AssetId == position.AssetId)
                .Select(x => (Flow: x, LocalDate: DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(x.OccurredAt, "America/Sao_Paulo").DateTime)))
                .Where(x => SameMonth(x.LocalDate, referenceMonth)).ToList();
            items[position.AssetId] = received.Count > 0
                ? new DividendForecastItem(position.AssetId, position.Asset!.Ticker, received.Sum(x => x.Flow.Amount), "Rendimento registrado", null,
                    received.Max(x => x.Flow.OccurredAt), received.Max(x => x.LocalDate))
                : item.PaymentDate.HasValue ? item : new DividendForecastItem(position.AssetId, position.Asset!.Ticker, null,
                    position.Quantity <= 0 ? "Sem posição atual" : "Sem pagamento informado neste mês", null, null);
        }
        var ordered = items.Values.Where(x => !stockPaymentsByAsset[x.AssetId].Contains(x)).Concat(stockItems).OrderBy(x => x.PaymentDate is null).ThenBy(x => x.PaymentDate)
            .ThenBy(x => x.Ticker, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.AssetId).ToList();
        return new DividendForecastResponse(decimal.Round(ordered.Sum(x => x.EstimatedMonthlyAmount ?? 0), 2), ordered, now, referenceMonth);
    }

    private sealed record QuantityAtDate(Guid AssetId, DateOnly BaseDate, decimal Quantity);

    private async Task<Dictionary<(Guid, DateOnly), decimal>> ReadQuantitiesAsync(Guid portfolioId,
        (Guid AssetId, DateOnly Date)[] dates, DateTimeOffset monthEnd, TimeZoneInfo zone, CancellationToken ct)
    {
        if (dates.Length == 0) return [];
        DateTimeOffset Cutoff(DateOnly date)
        {
            if (date == DateOnly.MaxValue) return monthEnd;
            var next = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var end = new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
            return end < monthEnd ? end : monthEnd;
        }

        var ids = dates.Select(x => x.AssetId).ToArray();
        if (db.Database.IsNpgsql())
        {
            var days = dates.Select(x => x.Date).ToArray();
            var ends = days.Select(Cutoff).ToArray();
            // One indexed lookup per distinct entitlement, in a single round trip.
            return await db.Database.SqlQuery<QuantityAtDate>($"""
                SELECT d.asset AS "AssetId", d.day AS "BaseDate", q."Quantity"
                FROM unnest({ids}, {days}, {ends}) AS d(asset, day, cutoff)
                CROSS JOIN LATERAL (
                    SELECT h."Quantity" FROM "PortfolioPositionQuantities" h
                    WHERE h."PortfolioId" = {portfolioId} AND h."AssetId" = d.asset AND h."RecordedAt" < d.cutoff
                    ORDER BY h."RecordedAt" DESC, h."Id" DESC LIMIT 1
                ) q
                """).ToDictionaryAsync(x => (x.AssetId, x.BaseDate), x => x.Quantity, ct);
        }

        var history = await db.PortfolioPositionQuantities.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && ids.Contains(x.AssetId) && x.RecordedAt < monthEnd)
            .OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id)
            .AsAsyncEnumerable().ToLookupAsync(x => x.AssetId, cancellationToken: ct);
        var result = new Dictionary<(Guid, DateOnly), decimal>();
        foreach (var pair in dates)
        {
            var end = Cutoff(pair.Date);
            if (history[pair.AssetId].FirstOrDefault(x => x.RecordedAt < end) is { } row) result[pair] = row.Quantity;
        }
        return result;
    }

    private static bool SameMonth(DateOnly date, DateOnly referenceMonth)
        => date.Year == referenceMonth.Year && date.Month == referenceMonth.Month;

    // Bound lock memory even when many distinct documents are requested.
    private static readonly SemaphoreSlim[] ReadLocks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1)).ToArray();

    private async Task<T> ReadDocumentAsync<T>(Document document, object cacheKey, Func<string?, T> parse, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (storage is null || extractor is null || string.IsNullOrWhiteSpace(document.FilePath)) return parse(null);
        var fileCache = string.IsNullOrWhiteSpace(document.FileHash) ? null : cache;
        if (fileCache is not null && fileCache.TryGetValue(cacheKey, out T? cached)) return cached!;
        var gate = ReadLocks[(uint)cacheKey.GetHashCode() % ReadLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (fileCache is not null && fileCache.TryGetValue(cacheKey, out cached)) return cached!;
            var extracted = await storage.ExtractTextAsync(document.FilePath, document.FileHash, extractor, ct);
            if (!extracted.Succeeded || string.IsNullOrWhiteSpace(extracted.Text)) return parse(null);
            var result = parse(extracted.Text);
            fileCache?.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(4) });
            return result;
        }
        catch (IOException) { return parse(null); }
        finally { gate.Release(); }
    }
}

public sealed record DividendForecastComponent(string Type, decimal AmountPerShare, decimal? EstimatedAmount, string AmountBasis, decimal? GrossAmountPerShare, string DocumentUrl, DateTimeOffset ReferenceDate);
public sealed record DividendForecastItem(Guid AssetId, string Ticker, decimal? EstimatedMonthlyAmount, string Source, string? DocumentUrl, DateTimeOffset? ReferenceDate, DateOnly? PaymentDate = null, IReadOnlyList<DividendForecastComponent>? Components = null);
public sealed record DividendForecastResponse(decimal EstimatedMonthlyAmount, IReadOnlyList<DividendForecastItem> Items, DateTimeOffset GeneratedAt, DateOnly ReferenceMonth);
public sealed record StockDistributionEvidence(StockDividendNotice Notice, Document Document, string Source);

internal sealed record FundPayment(FiiDistributionNotice Notice, Document Document, bool FromNotice)
{
    public DividendForecastItem? ToItem(PortfolioPosition position, decimal? quantity)
    {
        var ticker = position.Asset!.Ticker;
        if (quantity is <= 0)
            return FromNotice ? new(position.AssetId, ticker, null, "Sem posição na data-base", null, null) : null;
        return new(position.AssetId, ticker,
            quantity is { } known ? decimal.Round(Notice.AmountPerUnit * known, 2) : null,
            !quantity.HasValue ? "Sem histórico de quantidade na data-base" : FromNotice ? "Aviso aos Cotistas" : "Documento analisado",
            Document.SourceUrl, Document.PublishedAt, Notice.PaymentDate);
    }
}

internal sealed record DistributionEvent(Guid AssetId, InvestmentEventType EventType, DateTimeOffset CreatedAt,
    string Summary, List<string> Facts, Document Document)
{
    public bool IsStockEvidence() => EventType == InvestmentEventType.Distribution
        ? DocumentClassificationPolicy.MayReportDistribution(AssetClass.BrazilianStock, Document.DocumentType,
            Document.SourceCategory, Document.SourceType, Document.SourceSpecies)
        : DocumentClassificationPolicy.IsShareholderNotice(Document.SourceCategory, Document.SourceType, Document.SourceSpecies);
}

public static partial class DividendForecastCalculator
{
    private static readonly DateOnly UpdatedJcpWithholdingStart = new(2026, 1, 1);

    // Require an explicit BRL amount per share. Totals, yields and vague amounts are ignored.
    [GeneratedRegex(@"(?:R\$\s*([0-9]{1,4}(?:\.[0-9]{3})*,[0-9]{1,4})\s*(?:por|/)\s*(?:cota|ação|acao))|(?:(?:por|/)\s*(?:cota|ação|acao)\s*(?:de|:)?\s*R\$\s*([0-9]{1,4}(?:\.[0-9]{3})*,[0-9]{1,4}))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerUnitAmount();

    [GeneratedRegex(@"\b(?:data\s+(?:de|do)\s+pagamento|pagamento|pagos?)(?:\s+(?:será|sera)\s+(?:realizado|efetuado))?\s*(?::|em|no\s+dia|no|para|previsto\s+para)?\s*(\d{1,2}[/-]\d{1,2}[/-]\d{4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentDatePattern();

    internal static FundPayment? FindFiiPayment(IEnumerable<DistributionEvent> events, DateOnly referenceMonth)
    {
        // The latest unambiguous distribution establishes the amount, subject to entitlement on the base date.
        foreach (var group in events.OrderByDescending(x => x.Document.PublishedAt).ThenByDescending(x => x.CreatedAt)
            .GroupBy(x => x.Document.Id))
        {
            var amounts = group.Select(TryReadPerUnitAmount).Distinct().ToList();
            var paymentDates = group.Select(TryReadPaymentDate).OfType<DateOnly>().Distinct().ToList();
            if (amounts.Count != 1 || amounts[0] is not { } amount || paymentDates.Count != 1
                || paymentDates[0].Year != referenceMonth.Year || paymentDates[0].Month != referenceMonth.Month) continue;
            var baseDate = FiiDistributionNoticeParser.ReadAnalysisBaseDate(string.Join("\n", group.SelectMany(x => x.Facts.Append(x.Summary))));
            return new(new FiiDistributionNotice(amount, paymentDates[0], baseDate), group.First().Document, FromNotice: false);
        }
        return null;
    }

    internal static IEnumerable<StockDistributionEvidence> ReadStockEvidence(IEnumerable<DistributionEvent> events, string ticker)
        => events.GroupBy(x => x.Document.Id)
            .SelectMany(group => ParseStockEvidence(string.Join("\n", group.SelectMany(x => x.Facts.Append(x.Summary)).Distinct()),
                group.First().Document, ticker));

    internal static IReadOnlyList<StockDistributionEvidence> ParseStockEvidence(string text, Document document, string ticker)
    {
        var isNotice = DocumentClassificationPolicy.IsShareholderNotice(document.SourceCategory, document.SourceType, document.SourceSpecies);
        return ToStockEvidence(ParseStockNotices(text, ticker, isNotice), document, isNotice).ToArray();
    }

    internal static IReadOnlyList<StockDividendNotice> ParseStockNotices(string text, string ticker, bool isNotice)
        => isNotice ? StockDividendNoticeParser.ParseAll(text, ticker) : StockDividendNoticeParser.ParseInstallments(text, ticker);

    internal static IEnumerable<StockDistributionEvidence> ToStockEvidence(IEnumerable<StockDividendNotice> notices, Document document, bool isNotice)
        => notices.Select(notice => new StockDistributionEvidence(notice, document, isNotice ? "Aviso aos Acionistas" : "Fato Relevante"));

    public static IReadOnlyList<DividendForecastItem> BuildStockItems(PortfolioPosition position, IEnumerable<StockDistributionEvidence> evidence, DateOnly referenceMonth,
        Func<PortfolioPosition, DateOnly?, decimal?>? quantityOn = null)
    {
        if (position.Asset is null) return [];
        // Publication recency resolves repeated or revised announcements of the same payment.
        var unique = evidence.OrderByDescending(x => x.Document.PublishedAt).ThenByDescending(x => x.Document.DiscoveredAt).ThenByDescending(x => x.Document.Id)
            .GroupBy(x => (x.Notice.Type, x.Notice.PaymentDate)).SelectMany(group => {
                var bases = group.Where(x => x.Notice.BaseDate.HasValue).Select(x => x.Notice.BaseDate!.Value).Distinct().ToList();
                // A summary omitting the base date must not add a second copy of an identified payment.
                var candidates = bases.Count > 1 ? group.Where(x => x.Notice.BaseDate.HasValue) : group;
                return candidates.GroupBy(x => x.Notice.BaseDate ?? (bases.Count == 1 ? bases[0] : (DateOnly?)null))
                    .Select(payments => (Evidence: payments.First(), BaseDate: payments.Key));
            })
            .Where(x => x.Evidence.Notice.PaymentDate.Year == referenceMonth.Year && x.Evidence.Notice.PaymentDate.Month == referenceMonth.Month)
            .Select(x => (x.Evidence, Quantity: quantityOn is null ? position.Quantity : quantityOn(position, x.BaseDate)))
            .Where(x => x.Quantity is null or > 0);
        return unique.GroupBy(x => x.Evidence.Notice.PaymentDate).OrderBy(x => x.Key).Select(group => {
            var entries = group.OrderBy(x => x.Evidence.Notice.Type).ToList();
            var first = entries[0].Evidence;
            var components = entries.Select(x => BuildStockComponent(x.Evidence, x.Quantity)).ToList();
            var source = entries.All(x => x.Evidence.Notice.Type == StockDistributionType.Dividend) ? first.Source
                : first.Source + " · " + string.Join(" + ", components.Select(x => x.Type + (x.AmountBasis switch
                {
                    nameof(StockDistributionAmountBasis.EstimatedNet) => " (líquido estimado)",
                    nameof(StockDistributionAmountBasis.Net) => " (líquido)",
                    nameof(StockDistributionAmountBasis.Gross) => " (bruto)",
                    _ => ""
                })).Distinct());
            var estimatedAmount = components.Any(x => x.EstimatedAmount.HasValue) ? components.Sum(x => x.EstimatedAmount) : null;
            return new DividendForecastItem(position.AssetId, position.Asset.Ticker, estimatedAmount, source,
                first.Document.SourceUrl, first.Document.PublishedAt, group.Key, components);
        }).ToList();
    }

    private static DividendForecastComponent BuildStockComponent(StockDistributionEvidence evidence, decimal? quantity)
    {
        var notice = evidence.Notice;
        var amount = notice.AmountPerShare;
        var basis = notice.AmountBasis;
        // Estimate statutory withholding only when the issuer confirms it and
        // the announcement, entitlement and payment are all in the new regime.
        if (notice.Type == StockDistributionType.Jcp && notice.WithholdingApplies && basis == StockDistributionAmountBasis.Gross
            && notice.BaseDate is { } baseDate && baseDate >= UpdatedJcpWithholdingStart
            && notice.PaymentDate >= UpdatedJcpWithholdingStart
            && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(evidence.Document.PublishedAt, "America/Sao_Paulo").DateTime) >= UpdatedJcpWithholdingStart)
        {
            amount *= 0.825m;
            basis = StockDistributionAmountBasis.EstimatedNet;
        }
        return new(notice.Type == StockDistributionType.Jcp ? "JCP" : "Dividendos", amount,
            quantity is { } knownQuantity ? decimal.Round(amount * knownQuantity, 2) : null,
            basis.ToString(), notice.GrossAmountPerShare, evidence.Document.SourceUrl, evidence.Document.PublishedAt);
    }

    private static decimal? TryReadPerUnitAmount(DistributionEvent item)
    {
        var values = new HashSet<decimal>();
        foreach (var fact in item.Facts.Append(item.Summary))
        {
            foreach (Match match in PerUnitAmount().Matches(fact))
            {
                var text = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Replace(".", "");
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"), out var value) && value > 0 && value <= 100)
                    values.Add(value);
            }
        }
        return values.Count == 1 ? values.Single() : null;
    }

    private static DateOnly? TryReadPaymentDate(DistributionEvent item)
    {
        var dates = new HashSet<DateOnly>();
        foreach (var fact in item.Facts.Append(item.Summary))
        {
            foreach (Match match in PaymentDatePattern().Matches(fact))
            {
                if (DateOnly.TryParseExact(match.Groups[1].Value, new[] { "d/M/yyyy", "dd/MM/yyyy", "d-M-yyyy", "dd-MM-yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    dates.Add(date);
            }
        }
        return dates.Count == 1 ? dates.Single() : null;
    }
}
