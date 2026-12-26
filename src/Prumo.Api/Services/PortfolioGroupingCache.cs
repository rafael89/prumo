using Microsoft.Extensions.Caching.Memory;
using Prumo.Application.Radar;

namespace Prumo.Api.Services;

public sealed class PortfolioGroupingCache : IDisposable
{
    // Count source rows across portfolios, independently of the PDF cache.
    private const int MaxRows = 20_000;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = MaxRows });
    private sealed record Entry<T, TResult>(T[] Sources, TResult Result);

    public IReadOnlyDictionary<Guid, Guid> Radar(Guid portfolioId, RadarCardSource[] sources)
        => GetOrBuild(portfolioId, sources, RadarCardGrouping.Build);

    internal TResult GetOrBuild<T, TResult>(Guid portfolioId, T[] sources, Func<T[], TResult> build)
    {
        var key = (portfolioId, typeof(T), typeof(TResult));
        // The worker can change data outside this process. A TTL alone cannot establish freshness.
        if (cache.TryGetValue(key, out Entry<T, TResult>? entry) && entry is not null
            && entry.Sources.AsSpan().SequenceEqual(sources)) return entry.Result;

        var result = build(sources);
        if (sources.Length is > 0 and <= MaxRows)
            cache.Set(key, new Entry<T, TResult>([.. sources], result), new MemoryCacheEntryOptions
            {
                Size = sources.Length, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
            });
        return result;
    }

    public void Dispose() => cache.Dispose();
}
