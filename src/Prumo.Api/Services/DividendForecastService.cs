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
        if (!await db.Portfolios.AnyAsync(x => x.Id == portfolioId, ct)) return null;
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
        var distributionPositions = positions.Where(x => x.Asset?.AssetClass is AssetClass.Fii or AssetClass.BrazilianStock)
            .ToDictionary(x => x.AssetId);
        var distributionAssetIds = distributionPositions.Keys.ToArray();
        var stockIds = distributionPositions.Values.Where(x => x.Asset!.AssetClass == AssetClass.BrazilianStock).Select(x => x.AssetId).ToHashSet();
        var quantityHistory = await db.PortfolioPositionQuantities.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && distributionAssetIds.Contains(x.AssetId) && x.RecordedAt < monthEnd)
            .OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.AssetId, x.RecordedAt, x.Quantity })
            .AsAsyncEnumerable().ToLookupAsync(x => x.AssetId, cancellationToken: ct);
        var flows = await db.PortfolioCashFlows.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && x.Type == PortfolioCashFlowType.Income
                && x.OccurredAt >= monthStart && x.OccurredAt < monthEnd && x.OccurredAt <= now)
            .Select(x => new { x.AssetId, x.OccurredAt, x.Amount }).ToListAsync(ct);
        var assetsWithIncome = flows.Select(x => x.AssetId).ToHashSet();
        decimal? QuantityOn(PortfolioPosition position, DateOnly? baseDate)
        {
            if (baseDate is not { } date) return position.Quantity;

            var historicalQuantity = quantityHistory[position.AssetId].FirstOrDefault(x =>
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.RecordedAt, timeZone).DateTime) <= date)?.Quantity;
            if (historicalQuantity.HasValue) return historicalQuantity;

            // An estimate using the current position must not replace income already recorded for the month.
            return stockIds.Contains(position.AssetId) && position.Quantity > 0 && !assetsWithIncome.Contains(position.AssetId)
                ? position.Quantity : null;
        }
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
            var noticeSummaries = noticeIds.Length == 0 ? new Dictionary<Guid, NoticeAnalysis?>() : await db.Documents.AsNoTracking()
                .Where(x => noticeIds.Contains(x.Id))
                .Select(x => new { x.Id, Analysis = db.DocumentAnalyses.Where(a => a.DocumentId == x.Id)
                    .OrderByDescending(a => a.CreatedAt).Select(a => new NoticeAnalysis(a.Id, a.Summary)).FirstOrDefault() })
                .ToDictionaryAsync(x => x.Id, x => x.Analysis, ct);
            var documentItems = new ConcurrentDictionary<Guid, IReadOnlyList<DividendForecastItem>>();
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
                        var analysis = noticeSummaries.GetValueOrDefault(document.Id);
                        var cacheKey = (document.Id, document.FileHash, ticker, analysis?.Id);
                        var notice = await ReadDocumentAsync(document, cacheKey,
                            text => FiiDistributionNoticeParser.Parse(text ?? "", ticker, analysis?.Summary), token);
                        if (notice is null || !SameMonth(notice.PaymentDate, referenceMonth)) continue;
                        var quantity = QuantityOn(position, notice.BaseDate);
                        documentItems[position.AssetId] = [quantity is > 0
                            ? new DividendForecastItem(document.AssetId, ticker,
                                decimal.Round(notice.AmountPerUnit * quantity.Value, 2), "Aviso aos Cotistas",
                                document.SourceUrl, document.PublishedAt, notice.PaymentDate)
                            : quantity is null
                                ? new DividendForecastItem(document.AssetId, ticker, null, "Sem histórico de quantidade na data-base",
                                    document.SourceUrl, document.PublishedAt, notice.PaymentDate)
                            : new DividendForecastItem(document.AssetId, ticker, null, "Sem posição na data-base", null, null)];
                        return;
                    }
                    if (DividendForecastCalculator.CalculateFii(position, events, referenceMonth, QuantityOn) is { } payment)
                        documentItems[position.AssetId] = [payment];
                    return;
                }

                var evidence = DividendForecastCalculator.ReadStockEvidence(events, ticker).ToList();
                foreach (var document in assetDocuments)
                {
                    var isNotice = DocumentClassificationPolicy.IsShareholderNotice(document.SourceCategory, document.SourceType, document.SourceSpecies);
                    var cacheKey = (document.Id, document.FileHash, ticker, isNotice);
                    var original = await ReadDocumentAsync(document, cacheKey,
                        text => text is null ? [] : DividendForecastCalculator.ParseStockNotices(text, ticker, isNotice), token);
                    if (original.Count > 0)
                        evidence.RemoveAll(x => x.Document.Id == document.Id);
                    else if (!evidence.Any(x => x.Document.Id == document.Id) && noticeSummaries.GetValueOrDefault(document.Id)?.Summary is { } summary)
                        original = DividendForecastCalculator.ParseStockNotices(summary, ticker, isNotice);
                    evidence.AddRange(DividendForecastCalculator.ToStockEvidence(original, document, isNotice));
                }
                documentItems[position.AssetId] = DividendForecastCalculator.BuildStockItems(position, evidence, referenceMonth, QuantityOn);
            });

            foreach (var (assetId, payments) in documentItems)
            {
                if (stockIds.Contains(assetId)) stockItems.AddRange(payments);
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

    private sealed record NoticeAnalysis(Guid Id, string Summary);

    private static bool SameMonth(DateOnly date, DateOnly referenceMonth)
        => date.Year == referenceMonth.Year && date.Month == referenceMonth.Month;

    private async Task<T> ReadDocumentAsync<T>(Document document, object cacheKey, Func<string?, T> parse, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (storage is null || extractor is null || string.IsNullOrWhiteSpace(document.FilePath)) return parse(null);
        if (cache is not null && cache.TryGetValue(cacheKey, out T? cached)) return cached!;
        try
        {
            await using var stream = await storage.OpenReadAsync(document.FilePath, ct);
            var extracted = await extractor.ExtractAsync(stream, ct);
            var result = parse(extracted.Succeeded ? extracted.Text : null);
            cache?.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(4) });
            return result;
        }
        catch (IOException) { return parse(null); }
    }
}

public sealed record DividendForecastComponent(string Type, decimal AmountPerShare, decimal? EstimatedAmount, string AmountBasis, decimal? GrossAmountPerShare, string DocumentUrl, DateTimeOffset ReferenceDate);
public sealed record DividendForecastItem(Guid AssetId, string Ticker, decimal? EstimatedMonthlyAmount, string Source, string? DocumentUrl, DateTimeOffset? ReferenceDate, DateOnly? PaymentDate = null, IReadOnlyList<DividendForecastComponent>? Components = null);
public sealed record DividendForecastResponse(decimal EstimatedMonthlyAmount, IReadOnlyList<DividendForecastItem> Items, DateTimeOffset GeneratedAt, DateOnly ReferenceMonth);
public sealed record StockDistributionEvidence(StockDividendNotice Notice, Document Document, string Source);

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

    internal static DividendForecastItem? CalculateFii(PortfolioPosition position, IEnumerable<DistributionEvent> events,
        DateOnly referenceMonth, Func<PortfolioPosition, DateOnly?, decimal?> quantityOn)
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
            var quantity = quantityOn(position, baseDate);
            if (quantity is <= 0) break;
            var document = group.First().Document;
            return new(position.AssetId, position.Asset!.Ticker,
                quantity is { } knownQuantity ? decimal.Round(amount * knownQuantity, 2) : null,
                quantity.HasValue ? "Documento analisado" : "Sem histórico de quantidade na data-base",
                document.SourceUrl, document.PublishedAt, paymentDates[0]);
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
