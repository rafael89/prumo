using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Prumo.Domain.Enums;

namespace Prumo.Application.Radar;

public sealed record RadarCardSource(Guid AnalysisId, Guid AssetId, AssetType AssetType,
    DateTimeOffset PublishedAt, InvestmentEventType EventType, string Summary, string? IssuerTicker = null);

/// <summary>Presentation grouping only: the original documents and events remain intact.</summary>
public static class RadarCardGrouping
{
    private static readonly HashSet<string> StopWords = new(
        "para pela pelo pelas pelos sobre apos entre referente referentes companhia empresa sociedade divulgado divulgacao publicacao documento documentos geral extraordinaria".Split(' '));
    private static readonly HashSet<string> MeetingTerms = new(
        "assembleia convocacao convocada convocou carta consulta deliberar aprovacao pauta prazo votacao voto votos votar manifestacao ate cotistas fundo nova com".Split(' '));
    private static readonly CultureInfo BrazilianPortuguese = CultureInfo.GetCultureInfo("pt-BR");

    public static IReadOnlyDictionary<Guid, Guid> Build(IEnumerable<RadarCardSource> sources)
    {
        var documents = sources.ToArray();
        var incorporations = FiiIncorporationGrouping.Build(documents
            .Where(x => x.AssetType == AssetType.Fii && x.IssuerTicker is not null
                && x.EventType is not (InvestmentEventType.Distribution or InvestmentEventType.FinancialResult))
            .Select(x => new FiiIncorporationSource(x.AnalysisId, x.IssuerTicker!, x.PublishedAt, x.Summary)));
        var result = new Dictionary<Guid, Guid>(incorporations);
        foreach (var issuer in documents.Where(x => !incorporations.ContainsKey(x.AnalysisId)).GroupBy(x => x.AssetId))
        {
            var cards = new List<List<RadarCardSource[]>>();
            foreach (var document in issuer.GroupBy(x => x.AnalysisId)
                .OrderBy(x => x.Min(s => s.PublishedAt)).ThenBy(x => x.Key))
            {
                var items = document.ToArray();
                var card = cards.FirstOrDefault(group => items[0].AssetType is AssetType.Stock or AssetType.Fii
                    && items[0].PublishedAt - group[0][0].PublishedAt <= TimeSpan.FromDays(7)
                    // Require a match with every document; do not merge unrelated stories through a bridge.
                    && group.All(other => items.Any(a => other.Any(b => Similar(a, b)))));
                if (card is null) { card = []; cards.Add(card); }
                card.Add(items);
                result[document.Key] = card[0][0].AnalysisId;
            }
        }
        return result;
    }

    private static bool Similar(RadarCardSource a, RadarCardSource b)
    {
        // Recurring cash payments and capital changes need explicit identity, not textual similarity.
        if (a.EventType is InvestmentEventType.Distribution or InvestmentEventType.CapitalRaise or InvestmentEventType.Liquidation
            || b.EventType is InvestmentEventType.Distribution or InvestmentEventType.CapitalRaise or InvestmentEventType.Liquidation)
            return false;
        if (a.EventType != b.EventType && !(Corporate(a.EventType) && Corporate(b.EventType))) return false;
        var leftText = Normalize(a.Summary);
        var rightText = Normalize(b.Summary);
        var leftAmounts = Regex.Matches(a.Summary, @"R\$\s*[\d.,]+").Select(x => x.Value.Replace(" ", "")).ToHashSet();
        var rightAmounts = Regex.Matches(b.Summary, @"R\$\s*[\d.,]+").Select(x => x.Value.Replace(" ", "")).ToHashSet();
        if (leftAmounts.Count > 0 && rightAmounts.Count > 0 && !leftAmounts.SetEquals(rightAmounts)) return false;
        if (a.AssetType == AssetType.Fii)
        {
            if (!Corporate(a.EventType) || !Corporate(b.EventType)) return false;
            var deadline = VotingDeadline(leftText);
            if (deadline is null || deadline != VotingDeadline(rightText)) return false;
            var agenda = AgendaTerms(leftText);
            return agenda.Count >= 3 && agenda.SetEquals(AgendaTerms(rightText));
        }

        var left = Tokens(leftText);
        var right = Tokens(rightText);
        // Results for different periods or with revised figures must remain separate.
        var leftNumbers = left.Where(x => x.Any(char.IsDigit)).ToHashSet();
        var rightNumbers = right.Where(x => x.Any(char.IsDigit)).ToHashSet();
        if (a.EventType == InvestmentEventType.FinancialResult && leftNumbers.Count > 0 && rightNumbers.Count > 0
            && !leftNumbers.SetEquals(rightNumbers)) return false;
        // An incorporation produces distinct acts (appraisal, board opinion, meeting call).
        // The named subsidiary is a stronger subject anchor than similarity of those acts.
        if (Corporate(a.EventType) && Corporate(b.EventType) && left.Contains("incorporacao") && right.Contains("incorporacao"))
        {
            var leftSubjects = Subsidiaries(a.Summary).ToHashSet();
            var rightSubjects = Subsidiaries(b.Summary).ToHashSet();
            if (leftSubjects.Count > 0 && rightSubjects.Count > 0)
                return leftSubjects.SetEquals(rightSubjects);
        }
        var common = left.Intersect(right).Count();
        return common >= 6 && common >= Math.Min(left.Count, right.Count) * .65
            && common >= left.Union(right).Count() * .4;
    }

    private static bool Corporate(InvestmentEventType type)
        => type is InvestmentEventType.CorporateAction or InvestmentEventType.AssetTransaction or InvestmentEventType.Governance;

    private static IEnumerable<string> Subsidiaries(string summary)
        => Regex.Matches(summary, @"\b(?:\p{Lu}[\p{L}\d]*[ .]+){2,10}(?i:Ltda)\b")
            .Select(x => string.Join(' ', Tokens(Normalize(x.Value)).Order()));

    private const string VotingDeadlinePattern = @"\b(?:votacao|votos?|votar|manifestacao)\b[^.!?;]{0,45}?\bate\s+(?:o dia\s+)?(\d{1,2}/\d{1,2}/\d{4}|\d{4}-\d{2}-\d{2}|\d{1,2} de [a-z]+ de \d{4})\b";

    private static DateOnly? VotingDeadline(string text)
    {
        if (!Regex.IsMatch(text, @"\b(?:convocacao|convocada|convocou)\b")
            || !Regex.IsMatch(text, @"\b(?:assembleia|age|carta[ -]consulta)\b")) return null;

        var deadlines = Regex.Matches(text, VotingDeadlinePattern).Select(match => match.Groups[1].Value).Distinct().ToArray();
        return deadlines.Length == 1 && DateOnly.TryParseExact(deadlines[0],
            ["d/M/yyyy", "yyyy-MM-dd", "d 'de' MMMM 'de' yyyy"], BrazilianPortuguese, DateTimeStyles.None, out var date)
            ? date : null;
    }

    private static HashSet<string> AgendaTerms(string text)
        => Tokens(Regex.Replace(text, VotingDeadlinePattern, " "))
            .Where(word => !MeetingTerms.Contains(word)).ToHashSet();

    internal static string Normalize(string text)
        => new(text.ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());

    private static HashSet<string> Tokens(string normalized)
        => Regex.Matches(normalized, @"[a-z0-9]+(?:[.,/%][0-9]+)*")
            .Select(x => x.Value).Where(x => (x.Length > 2 || x.Any(char.IsDigit)) && !StopWords.Contains(x)).ToHashSet();
}
