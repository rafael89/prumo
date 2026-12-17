using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prumo.Application.Contributions;
using Prumo.Application.Portfolio;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Prumo.Infrastructure.Reconciliation;

namespace Prumo.Api.Services;

internal static class ContributionPlanningQueries
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public static async Task<ContributionPlanningContext> BuildAsync(PrumoDbContext db, Guid portfolioId,
        IReadOnlyList<CanonicalTransactionDto> transactions, IReadOnlyList<ContributionCandidate> candidates,
        PortfolioHealthResult health, DateTimeOffset now, CancellationToken ct)
    {
        var local = TimeZoneInfo.ConvertTime(now, SaoPaulo);
        var month = new DateOnly(local.Year, local.Month, 1);
        var buys = transactions.Where(t => t.Type == nameof(PortfolioTransactionType.Buy) && t.OccurredAt <= now).ToArray();
        var pace = ContributionPlanning.Estimate(month, buys.Where(t => !t.HasFieldConflict).Select(t =>
        {
            // B3 reports use a calendar date at UTC midnight, not an instant in São Paulo.
            var date = t.DatePrecision == nameof(FinancialDatePrecision.Exact) ? TimeZoneInfo.ConvertTime(t.OccurredAt, SaoPaulo) : t.OccurredAt;
            return new ContributionMonth(new(date.Year, date.Month, 1), t.TotalAmount);
        }));
        var memory = await Retrospective(db, portfolioId, buys, now, ct);
        var classes = health.AllocationDeviations.Select(x => x.AssetClass).Union(candidates.Select(x => x.AssetClass))
            .Order().Select(assetClass =>
            {
                var group = candidates.Where(c => c.AssetClass == assetClass).ToArray();
                var eligible = group.Where(c => !c.HasBlock).ToArray();
                var target = health.AllocationDeviations.FirstOrDefault(x => x.AssetClass == assetClass)?.TargetPercentage ?? 0;
                return new PlanningClass(assetClass, target, group.Sum(x => x.CurrentValue), eligible.Length > 0 && target > 0,
                    eligible.Length > 0 && eligible.All(c => c.UnitPrice > 0) ? eligible.Min(x => x.UnitPrice) : null);
            }).ToArray();
        return new(month, pace, memory, classes);
    }

    private static async Task<ContributionRetrospective> Retrospective(PrumoDbContext db, Guid portfolioId,
        CanonicalTransactionDto[] buys, DateTimeOffset now, CancellationToken ct)
    {
        var guidance = await db.ContributionGuidances.AsNoTracking()
            .Where(x => x.PortfolioId == portfolioId && x.GeneratedAt <= now && x.Allocations.Any()
                && db.ContributionGuidanceJobs.Any(j => j.ContributionGuidanceId == x.Id && j.Status == ContributionGuidanceJobStatus.Completed))
            .OrderByDescending(x => x.GeneratedAt).ThenBy(x => x.Id).Take(12)
            .Select(x => new { x.Id, Items = x.Allocations.Select(a => new { a.AssetId, a.Ticker, a.Amount }).ToList() })
            .ToListAsync(ct);
        if (guidance.Count == 0) return new(0, 0, 0, 0, 0, 0, null, null, null, []);
        var ids = guidance.Select(x => x.Id).ToArray();
        var links = await db.PortfolioTransactions.AsNoTracking().Where(t => t.PortfolioId == portfolioId
            && t.ContributionGuidanceId.HasValue && ids.Contains(t.ContributionGuidanceId.Value))
            .ToDictionaryAsync(t => t.Id, t => t.ContributionGuidanceId!.Value, ct);
        var actual = new Dictionary<Guid, Dictionary<Guid, decimal>>();
        foreach (var buy in buys)
        {
            var linked = buy.SourceRecordIds.Where(links.ContainsKey).Select(id => links[id]).Distinct().ToArray();
            if (linked.Length != 1) continue;
            if (!actual.TryGetValue(linked[0], out var amounts)) actual[linked[0]] = amounts = new();
            foreach (var item in buy.Items)
                amounts[item.AssetId] = amounts.GetValueOrDefault(item.AssetId) + decimal.Round(item.UnitPrice * item.Quantity, 2);
        }

        var assetIds = guidance.SelectMany(g => g.Items).Where(a => a.AssetId.HasValue).Select(a => a.AssetId!.Value).Distinct().ToArray();
        var tickers = await db.Assets.AsNoTracking().Where(x => assetIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Ticker, ct);
        var frequent = guidance.SelectMany(g => g.Items.Select(a => new
            {
                Ticker = a.Ticker ?? tickers.GetValueOrDefault(a.AssetId ?? Guid.Empty),
                Purchased = a.AssetId.HasValue && actual.GetValueOrDefault(g.Id)?.ContainsKey(a.AssetId.Value) == true
            })).Where(x => x.Ticker != null).GroupBy(x => x.Ticker!)
            .Select(g => new RepeatedRecommendation(g.Key, g.Count(), g.Count(x => x.Purchased)))
            .Where(x => x.Recommendations > 1).OrderByDescending(x => x.Recommendations).ThenBy(x => x.Ticker, StringComparer.Ordinal).Take(3).ToArray();
        var complete = guidance.Count(g => actual.TryGetValue(g.Id, out var items)
            && g.Items.All(a => a.AssetId.HasValue && items.ContainsKey(a.AssetId.Value)));
        var effects = new List<(decimal Suggested, decimal Executed, decimal Concentration)>();
        if (actual.Count > 0)
        {
            var executedIds = actual.Keys.ToArray();
            var seen = new HashSet<Guid>();
            // Read only linked decisions. Project just the original holdings, never today's prices or targets.
            var jobs = db.ContributionGuidanceJobs.AsNoTracking().Where(x => x.PortfolioId == portfolioId
                && executedIds.Contains(x.ContributionGuidanceId) && x.Status == ContributionGuidanceJobStatus.Completed)
                .OrderByDescending(x => x.CreatedAt).Select(x => new { x.ContributionGuidanceId, x.CandidatesJson });
            await foreach (var job in jobs.AsAsyncEnumerable().WithCancellation(ct))
            {
                var id = job.ContributionGuidanceId;
                if (!seen.Add(id)) continue;
                var plan = guidance.Single(g => g.Id == id).Items;
                if (plan.Any(a => !a.AssetId.HasValue)) continue;
                var proposed = plan.GroupBy(a => a.AssetId!.Value).ToDictionary(g => g.Key, g => g.Sum(a => a.Amount));
                var effect = Replay(job.CandidatesJson, proposed, actual[id]);
                if (effect.HasValue) effects.Add(effect.Value);
            }
        }
        return new(guidance.Count, actual.Count, complete, guidance.Sum(g => g.Items.Sum(a => a.Amount)),
            actual.Values.Sum(x => x.Values.Sum()), effects.Count,
            effects.Count == 0 ? null : decimal.Round(effects.Average(x => x.Suggested), 2),
            effects.Count == 0 ? null : decimal.Round(effects.Average(x => x.Executed), 2),
            effects.Count == 0 ? null : decimal.Round(effects.Average(x => x.Concentration), 2), frequent);
    }

    private sealed record Snapshot(Holding[]? Candidates);
    private sealed record Holding(Identifier? Identity, decimal CurrentValue, AssetClass AssetClass, decimal TargetClassWeight);
    private sealed record Identifier(Guid? AssetId);

    private static (decimal, decimal, decimal)? Replay(string json, Dictionary<Guid, decimal> planned, Dictionary<Guid, decimal> executed)
    {
        Holding[]? positions;
        try { positions = JsonSerializer.Deserialize<Snapshot>(json)?.Candidates; }
        catch (JsonException) { return null; }
        if (positions is not { Length: > 0 } || positions.Any(x => x?.Identity?.AssetId == null)) return null;
        var keys = positions.Select(x => x.Identity!.AssetId!.Value).ToHashSet();
        if (keys.Count != positions.Length || !keys.IsSupersetOf(planned.Keys) || !keys.IsSupersetOf(executed.Keys)) return null;
        var groups = positions.GroupBy(p => p.AssetClass).ToArray();
        if (positions.Sum(p => p.CurrentValue) <= 0 || Math.Abs(groups.Sum(g => g.First().TargetClassWeight) - 100) > .01m) return null;
        (decimal Gap, decimal Largest) Impact(Dictionary<Guid, decimal> purchases)
        {
            decimal Value(Holding p) => p.CurrentValue + purchases.GetValueOrDefault(p.Identity!.AssetId!.Value);
            var total = positions.Sum(Value);
            return (groups.Sum(g => Math.Abs(g.Sum(Value) / total * 100 - g.First().TargetClassWeight)), positions.Max(Value) / total * 100);
        }
        var before = Impact([]);
        var after = Impact(executed);
        return (before.Gap - Impact(planned).Gap, before.Gap - after.Gap, before.Largest - after.Largest);
    }
}
