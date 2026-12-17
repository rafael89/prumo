using System.Globalization;
using System.Text.RegularExpressions;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;

namespace Prumo.Application.Radar;

public static partial class TradingAlertPolicy
{
    private static readonly TimeZoneInfo MarketZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private static readonly CultureInfo Portuguese = CultureInfo.GetCultureInfo("pt-BR");

    public static DateOnly MarketDate(DateTimeOffset instant)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, MarketZone).DateTime);

    public static bool IsExpired(RadarEventDetails? details, DateTimeOffset now)
        => details?.TradingAlertThrough is { } through && through < MarketDate(now);

    // Only a dedicated notice can expire as a whole. Never infer expiry from the
    // publication date, an ordinary deadline or the model's occurredAt.
    public static RadarEventDetails? Detect(string text, DateTimeOffset publishedAt)
    {
        if (!text.Contains("rebalanceamento", StringComparison.OrdinalIgnoreCase)) return null;
        var source = RadarEventPolicy.Normalize(text);
        if (Cancellation().IsMatch(source)) return null;
        var schedule = Schedule().Matches(source);
        if (schedule.Count != 1) return null;
        var announcement = schedule[0];
        var warning = Warning().Match(source, announcement.Index);
        if (!warning.Success || warning.Index - announcement.Index > 500) return null;
        var evidence = source[announcement.Index..(warning.Index + warning.Length)];
        var dates = ExplicitDate().Matches(evidence);
        if (dates.Count != 1 || !DateOnly.TryParseExact(dates[0].Value,
            ["d/M/yyyy", "d 'de' MMMM 'de' yyyy"], Portuguese, DateTimeStyles.None, out var date)
            || date < MarketDate(publishedAt)) return null;

        return new RadarEventDetails(Evidence: evidence, Importance: nameof(AnalysisImportance.Relevant),
            ImpactDirection: "Neutral", ConsequenceEvidence: warning.Value, TradingAlertThrough: date);
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Date = @"\b\d{1,2}(?:/\d{1,2}/| de \p{L}+ de )\d{4}\b";
    private const string Rebalance = @"\brebalanceamento\b[^.;!?]{0,85}?\bíndice\b";
    private const string Future = @"(?<!não )\b(?:haverá|ocorrerá|será realizado|será efetuado|está previsto)\b";

    [GeneratedRegex(@"\b(?:cancelado|cancelamento|adiado|adiamento|suspenso|não ocorrerá|não haverá)\b", Options)]
    private static partial Regex Cancellation();

    [GeneratedRegex(Date, Options)]
    private static partial Regex ExplicitDate();

    [GeneratedRegex(Date + @"[,]? " + Future + @" (?:o |um )?" + Rebalance
        + "|" + Future + @" (?:o |um )?" + Rebalance + @"[^.;!?]{0,120}?" + Date
        + "|" + Rebalance + @"[^.;!?]{0,85}?" + Future + @"[^.;!?]{0,80}?" + Date, Options)]
    private static partial Regex Schedule();

    [GeneratedRegex(@"(?<!não )\b(?:pode|poderá) (?:provocar|gerar|causar|ocasionar|resultar em) (?:oscilações|variações|movimentações) (?:atípicas|anormais|incomuns) [^.;!?]{0,65}?\b(?:preço|cotação|volume de negociação)\b(?: e no volume de negociação)?", Options)]
    private static partial Regex Warning();
}
