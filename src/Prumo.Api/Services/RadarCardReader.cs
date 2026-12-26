using Microsoft.EntityFrameworkCore;
using Prumo.Application.Radar;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Api.Services;

internal static class RadarCardReader
{
    public static async Task<IReadOnlyDictionary<Guid, Guid>> ReadAsync(PrumoDbContext db, Guid portfolioId, CancellationToken ct, PortfolioGroupingCache? cache)
    {
        var sources = await db.PortfolioAssessments.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && x.InvestmentEvent!.DocumentAnalysis!.Document != null)
            .OrderBy(x => x.InvestmentEventId).ThenBy(x => x.Id)
            .Select(x => new
            {
                IsEligible = RadarEligibilityPolicy.IsEligible(x.InvestmentEvent!.EventType, x.InvestmentEvent.DocumentAnalysis!.Classification,
                    x.InvestmentEvent.DocumentAnalysis.Document!.SourceCategory,
                    x.InvestmentEvent.DocumentAnalysis.Document.SourceType,
                    x.InvestmentEvent.DocumentAnalysis.Document.SourceSpecies, x.InvestmentEvent.RadarDetails),
                Source = new RadarCardSource(x.InvestmentEvent.DocumentAnalysisId,
                x.InvestmentEvent.DocumentAnalysis!.Document!.AssetId,
                x.InvestmentEvent.DocumentAnalysis.Document.Asset!.AssetType,
                x.InvestmentEvent.DocumentAnalysis.Document.PublishedAt,
                x.InvestmentEvent.EventType, x.InvestmentEvent.Summary,
                x.InvestmentEvent.DocumentAnalysis.Document.Asset.Ticker)
            }).ToListAsync(ct);
        var eligible = sources.Where(x => x.IsEligible).Select(x => x.Source).ToArray();
        return cache?.Radar(portfolioId, eligible) ?? RadarCardGrouping.Build(eligible);
    }
}
