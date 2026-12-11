using System.Globalization;
using System.Text.RegularExpressions;

namespace Prumo.Application.Radar;

public sealed record FiiIncorporationSource(Guid AnalysisId, string IssuerTicker, DateTimeOffset PublishedAt, string Summary);

public static partial class FiiIncorporationGrouping
{
    private static readonly CultureInfo BrazilianPortuguese = CultureInfo.GetCultureInfo("pt-BR");

    [GeneratedRegex(@"\bincorporacao (?:d[eo] )?(?:(?:fii|fundo) )?(?<incorporated>[a-z]{4}(?:11)?) pel[oa] (?:(?:fii|fundo) )?(?<incorporating>[a-z]{4}(?:11)?)\b")]
    private static partial Regex Incorporation();

    [GeneratedRegex(@"\b(?:efetivacao|conclusao) (?:da|de) $")]
    private static partial Regex CompletionBefore();

    [GeneratedRegex(@"^,? (?:(?:com (?:efetivacao|conclusao))|(?:(?:sera|foi) )?efetivada)\b")]
    private static partial Regex CompletionAfter();

    [GeneratedRegex(@"\b(?:convocacao|votacao|deliberacao|deliberar|proposta|aprovacao|aprovou)\b")]
    private static partial Regex EarlierStage();

    [GeneratedRegex(@"[.!?;]|\b(?:conversao|liquidacao|credito|emissao|extincao)\b")]
    private static partial Regex NextDetail();

    [GeneratedRegex(@"\b(?:\d{1,2}/\d{1,2}/\d{4}|\d{4}-\d{2}-\d{2}|\d{1,2} de [a-z]+ de \d{4})\b")]
    private static partial Regex Date();

    public static IReadOnlyDictionary<Guid, Guid> Build(IEnumerable<FiiIncorporationSource> sources)
    {
        var milestones = sources.SelectMany(ReadMilestones).GroupBy(x => x.AnalysisId)
            .Select(group => new
            {
                Id = group.Key,
                PublishedAt = group.First().PublishedAt,
                Parties = group.Select(x => x.Parties).Distinct().Take(2).ToArray(),
                Dates = group.Select(x => x.EffectiveDate).Where(date => date.HasValue).Distinct().Take(2).ToArray()
            })
            .Where(x => x.Parties.Length == 1 && x.Dates.Length <= 1)
            .Select(x => new Milestone(x.Id, x.PublishedAt, x.Parties[0], x.Dates.SingleOrDefault()));

        var result = new Dictionary<Guid, Guid>();
        foreach (var operation in milestones.GroupBy(x => x.Parties))
        {
            var groups = new List<List<Milestone>>();
            foreach (var milestone in operation.OrderBy(x => x.PublishedAt).ThenBy(x => x.AnalysisId))
            {
                // Undated announcements must not bridge two conflicting effective dates.
                var group = groups.FirstOrDefault(group => milestone.PublishedAt - group[0].PublishedAt <= TimeSpan.FromDays(7)
                    && group.All(other => other.EffectiveDate is null || milestone.EffectiveDate is null || other.EffectiveDate == milestone.EffectiveDate));
                if (group is null) { group = []; groups.Add(group); }
                group.Add(milestone);
            }
            foreach (var group in groups.Where(group => group.Count > 1))
                foreach (var milestone in group)
                    result.Add(milestone.AnalysisId, group[0].AnalysisId);
        }
        return result;
    }

    private static IEnumerable<Milestone> ReadMilestones(FiiIncorporationSource source)
    {
        if (!source.Summary.Contains("incorpora", StringComparison.OrdinalIgnoreCase)) yield break;
        var text = RadarEventPolicy.Normalize(RadarCardGrouping.Normalize(source.Summary));
        foreach (Match match in Incorporation().Matches(text))
        {
            var incorporated = CanonicalTicker(match.Groups["incorporated"].Value);
            var incorporating = CanonicalTicker(match.Groups["incorporating"].Value);
            if (incorporated == incorporating || (source.IssuerTicker != incorporated && source.IssuerTicker != incorporating)) continue;

            var before = text[..match.Index];
            var clauseStart = before.LastIndexOfAny(['.', '!', '?', ';']) + 1;
            var after = text[(match.Index + match.Length)..];
            if (EarlierStage().IsMatch(before[clauseStart..]) || (!CompletionBefore().IsMatch(before) && !CompletionAfter().IsMatch(after))) continue;

            // Conversion and issuance can occur on different dates from the incorporation.
            var date = Date().Match(NextDetail().Split(after, 2)[0]);
            yield return new Milestone(source.AnalysisId, source.PublishedAt, (incorporated, incorporating),
                DateOnly.TryParseExact(date.Value, ["d/M/yyyy", "yyyy-MM-dd", "d 'de' MMMM 'de' yyyy"],
                    BrazilianPortuguese, DateTimeStyles.None, out var effectiveDate) ? effectiveDate : null);
        }
    }

    private static string CanonicalTicker(string ticker) => (ticker.Length == 4 ? ticker + "11" : ticker).ToUpperInvariant();

    private sealed record Milestone(Guid AnalysisId, DateTimeOffset PublishedAt, (string Incorporated, string Incorporating) Parties, DateOnly? EffectiveDate);
}
