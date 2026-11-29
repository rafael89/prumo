using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Prumo.Application.Radar;
using Prumo.Domain.Enums;

namespace Prumo.Api.Services;

internal static partial class GovernanceNewsDeduplication
{
    private const string Person = @"(?<person>\p{Lu}[\p{L}’'\-]+(?: (?:(?:da|das|de|do|dos|e) )?\p{Lu}[\p{L}’'\-]+){1,8})";
    private const string Role = @"(?i:(?:nov[oa] )?(?:president[ea] d[oa]|presidir o) conselho (?<board>de administração|fiscal))\b";
    private const string PersonTitle = @"(?:[oa] )?(?:conselheir[oa] )?Sra?\. ";
    private static readonly CultureInfo BrazilianPortuguese = CultureInfo.GetCultureInfo("pt-BR");

    [GeneratedRegex(@"\b(?i:eleição (?:de|do|da)|(?<!não )(?:elegeu|elegeram|eleger)) "
        + @"(?i:(?:por [^.!?;]{1,150}? (?=" + PersonTitle + @"))?(?:[oa] )?(?:conselheir[oa] )?(?:Sra?\. )?)" + Person
        + @",? (?i:como |para (?:exercer )?(?:o cargo de )?)" + Role
        + "|" + Person + @" (?i:(?:(?:foi|é) )?eleit[oa] (?:como |para (?:o cargo de )?)?)" + Role, RegexOptions.CultureInvariant)]
    private static partial Regex Election();

    [GeneratedRegex(@"\breunião\b[^.!?;]{0,120}?\bem (?<date>\d{1,2} de \p{L}+ de 20\d{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetingDate();

    [GeneratedRegex(@"\b(?:mandato|vigência)\b[^.;]{0,70}\baté\b[^.;\d]{0,70}\b(?<year>20\d{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TermEndYear();

    public static (Guid[] Duplicates, IReadOnlyDictionary<Guid, string> Headlines) Group(IEnumerable<GovernanceNewsCandidate> candidates)
    {
        var elections = new Dictionary<(Guid AssetId, string Person, string Board), List<ElectionDate>>();
        var duplicates = new List<Guid>();
        var headlines = new Dictionary<Guid, string>();
        foreach (var candidate in candidates)
        {
            if (candidate.Events.Count > 1) continue;
            var newsEvent = candidate.Events.SingleOrDefault();
            if (newsEvent is not null && newsEvent.Type is not (InvestmentEventType.Governance or InvestmentEventType.CorporateAction or InvestmentEventType.Other)) continue;
            var identities = ReadIdentities(candidate.Summary).Concat(ReadIdentities(newsEvent?.Summary))
                .DistinctBy(identity => (identity.Person.ToUpperInvariant(), identity.Board.ToUpperInvariant())).Take(2).ToArray();
            if (identities.Length != 1) continue;

            var summary = RadarEventPolicy.Normalize($"{candidate.Summary} {newsEvent?.Summary}");
            var occurred = ReadMeetingDate(summary) ?? (newsEvent?.OccurredAt is { } date ? DateOnly.FromDateTime(date.Date) : (DateOnly?)null);
            var published = DateOnly.FromDateTime(candidate.PublishedAt.Date);
            var termEnd = TermEndYear().Match(summary).Groups["year"].Value;
            var electionDate = new ElectionDate(occurred, published, termEnd);
            var (person, board) = identities[0];
            var key = (candidate.AssetId, person.ToUpperInvariant(), board.ToUpperInvariant());
            if (!elections.TryGetValue(key, out var known)) elections[key] = known = [];
            if (known.Any(previous => IsSameElection(previous, electionDate)))
                duplicates.Add(candidate.AnalysisId);
            else
            {
                known.Add(electionDate);
                var boardName = board.Equals("fiscal", StringComparison.OrdinalIgnoreCase) ? "Conselho Fiscal" : "Conselho de Administração";
                headlines.Add(candidate.AnalysisId, $"Eleição de {person} para a presidência do {boardName}.");
            }
        }

        return (duplicates.ToArray(), headlines);
    }

    private static IEnumerable<(string Person, string Board)> ReadIdentities(string? text) => text is null
        ? []
        : Election().Matches(RadarEventPolicy.Normalize(text.Normalize(NormalizationForm.FormC)))
            .Select(match => (match.Groups["person"].Value, match.Groups["board"].Value));

    private static DateOnly? ReadMeetingDate(string summary)
    {
        var dates = MeetingDate().Matches(summary).Select(match => match.Groups["date"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return dates.Length == 1 && DateOnly.TryParseExact(dates[0], "d 'de' MMMM 'de' yyyy", BrazilianPortuguese,
            DateTimeStyles.None, out var date) ? date : null;
    }

    private static bool IsSameElection(ElectionDate previous, ElectionDate current)
    {
        if (previous.TermEndYear.Length > 0 && current.TermEndYear.Length > 0 && previous.TermEndYear != current.TermEndYear)
            return false;
        return previous.Occurred is not null && current.Occurred is not null
            ? previous.Occurred == current.Occurred
            : Math.Abs((previous.Occurred ?? previous.Published).DayNumber - (current.Occurred ?? current.Published).DayNumber) <= 1;
    }

    private sealed record ElectionDate(DateOnly? Occurred, DateOnly Published, string TermEndYear);
}

internal sealed record GovernanceNewsCandidate(Guid AnalysisId, Guid AssetId, DateTimeOffset PublishedAt, string Summary, List<GovernanceNewsEvent> Events);

internal sealed record GovernanceNewsEvent(InvestmentEventType Type, string Summary, DateTimeOffset? OccurredAt);
