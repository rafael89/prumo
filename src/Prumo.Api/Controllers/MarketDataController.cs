using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prumo.Infrastructure.MarketData;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Api.Controllers;

[ApiController]
[Route("api/assets/{assetId:guid}/prices")]
public sealed class MarketDataController(PrumoDbContext db, MarketDataService prices) : ControllerBase
{
    [HttpGet("latest")]
    public async Task<ActionResult<PriceDto>> Latest(Guid assetId, CancellationToken ct)
    {
        if (!await db.Assets.AnyAsync(x => x.Id == assetId, ct)) return NotFound();
        var price = await prices.GetLatestAsync(assetId, ct);
        return price is null ? NotFound("Market data unavailable") : Ok(ToDto(price));
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PriceDto>>> History(Guid assetId, DateOnly? from, DateOnly? to, int limit = 366, CancellationToken ct = default)
    {
        if (!await db.Assets.AnyAsync(x => x.Id == assetId, ct)) return NotFound();
        limit = Math.Clamp(limit, 1, 2000);
        var query = db.AssetPrices.AsNoTracking().Where(x => x.AssetId == assetId);
        if (from.HasValue) query = query.Where(x => x.PriceDate >= from.Value);
        if (to.HasValue) query = query.Where(x => x.PriceDate <= to.Value);
        return Ok(await query.OrderByDescending(x => x.PriceDate).ThenByDescending(x => x.FetchedAt).Take(limit).Select(x => ToDto(x)).ToListAsync(ct));
    }

    [HttpGet("as-of/{date}")]
    public async Task<ActionResult<PriceLookupDto>> AsOf(Guid assetId, DateOnly date, CancellationToken ct)
    {
        if (!await db.Assets.AnyAsync(x => x.Id == assetId, ct)) return NotFound();
        var price = await prices.GetAsOfAsync(assetId, date, ct);
        return Ok(new PriceLookupDto(date, price is null ? null : ToDto(price)));
    }

    private static PriceDto ToDto(Prumo.Domain.Entities.AssetPrice x) => new(x.PriceDate, x.Close, x.Currency, x.Source, x.FetchedAt);

    [HttpGet("/api/portfolios/{portfolioId:guid}/market-valuation")]
    public async Task<ActionResult<MarketValuationDto>> Valuation(Guid portfolioId, CancellationToken ct)
    {
        var positions = db.PortfolioPositions.AsNoTracking().Where(x => x.PortfolioId == portfolioId)
            .Select(x => new
            {
                x.Asset!.Ticker, x.Quantity, x.CurrentValue,
                Price = db.AssetPrices.Where(p => p.AssetId == x.AssetId)
                    .OrderByDescending(p => p.PriceDate).ThenByDescending(p => p.FetchedAt)
                    .Select(p => new PriceDto(p.PriceDate, p.Close, p.Currency, p.Source, p.FetchedAt))
                    .FirstOrDefault()
            });
        var items = new List<MarketValuationItemDto>();
        await foreach (var position in positions.AsAsyncEnumerable().WithCancellation(ct))
        {
            var price = position.Price;
            items.Add(new(position.Ticker, position.Quantity, price?.Close,
                price is null ? position.CurrentValue : position.Quantity * price.Close, price));
        }
        if (items.Count == 0 && !await db.Portfolios.AnyAsync(x => x.Id == portfolioId, ct)) return NotFound();
        var priced = items.Count(x => x.Value.HasValue);
        return Ok(new MarketValuationDto(items.Sum(x => x.Value ?? 0), priced == items.Count ? "Complete" : priced == 0 ? "Unavailable" : "Partial", priced, items.Count, items));
    }
}

public sealed record PriceDto(DateOnly PriceDate, decimal Close, string Currency, string Source, DateTimeOffset FetchedAt);
public sealed record PriceLookupDto(DateOnly RequestedDate, PriceDto? Price);
public sealed record MarketValuationDto(decimal KnownValue, string Coverage, int PricedAssets, int TotalAssets, IReadOnlyList<MarketValuationItemDto> Items);
public sealed record MarketValuationItemDto(string Ticker, decimal Quantity, decimal? Close, decimal? Value, PriceDto? Price);
