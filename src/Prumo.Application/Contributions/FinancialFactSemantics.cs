using System.Globalization;
using System.Text.RegularExpressions;
using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

// Read-only interpretation of document excerpts. Never change the stored fact.
public static class FinancialFactSemantics
{
    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    public static MetricEvidence Interpret(string ticker, MetricEvidence fact)
    {
        if (fact.SourceType != MetricEvidenceSourceType.Document || fact.OriginalMetric != null) return fact;
        var text = fact.SourceReference ?? "";
        var metric = fact.Metric;
        MetricEvidence Exclude(string reason) => fact with { Exclusion = reason, OriginalMetric = fact.Metric, OriginalPeriod = fact.PeriodType };
        foreach (Match match in Regex.Matches(text, @"\b[A-Z]{4}\d{1,2}\b"))
            if (!match.Value.Equals(ticker, StringComparison.OrdinalIgnoreCase)) return Exclude("OtherIssuer");
        if (ticker.Length >= 4 && Regex.Match(text, @"^([A-Z]{4}):\s") is { Success: true } owner
            && !ticker.StartsWith(owner.Groups[1].Value, StringComparison.OrdinalIgnoreCase)
            && Has(text, @"patrim[oô]nio l[ií]quido")) return Exclude("UncertainIssuer");
        if (Has(text, @"\b(meta[s]?|guidance|limite[s]?|proje[çc][ãa]o|projetad[oa]|previst[oa]|target|forecast|minimum|m[ií]nim[oa])\b"))
            return Exclude("NotRealized");
        if (Has(text, @"\b(por (?:cota|a[çc][ãa]o)|per (?:share|unit)|/\s*cota)\b"))
            return Exclude("PerUnit");
        if (metric == "Revenue" && Has(text, @"amortiza|restitui[çc]|devolu[çc].*capital")) return Exclude("CapitalReturn");
        if (metric == "Equity" && Has(text, @"capital social|share capital|paid.in capital")) return Exclude("ShareCapital");
        if (metric == "TotalDebt")
        {
            var net = Has(text, @"d[ií]vida\s+l[ií]quida|net debt");
            var gross = Has(text, @"d[ií]vida\s+bruta|gross debt");
            var liabilities = Has(text, @"passivo|liabilities");
            if (net && gross || liabilities && (net || gross)) return Exclude("AmbiguousDebt");
            if (liabilities) metric = "Liabilities";
            else if (net) metric = "NetDebt";
            else if (!gross && !Has(text, @"d[ií]vida total|total debt")) return Exclude("UnspecifiedDebt");
        }
        if (fact.Unit == "currency" && (string.IsNullOrWhiteSpace(fact.Currency) ||
            text.Contains("US$") && fact.Currency != "USD" || text.Contains("R$") && fact.Currency != "BRL"))
            return Exclude("Currency");
        var accumulated = Regex.Match(text, @"\b(3|6|9)\s*(?:M(?:\d{2,4})?\b|meses\b|months\b)", RegexOptions.IgnoreCase);
        var quarter = Has(text, @"\b[1-4][TQ]\d{2}\b|\btrimestre\b");
        if (accumulated.Success && quarter || Has(text, @"\bacumulad[oa]\b") && !accumulated.Success)
            return Exclude("AmbiguousPeriod");
        var period = fact.PeriodType;
        if (period != FinancialPeriodType.PointInTime)
        {
            if (accumulated.Success)
            {
                metric += "." + accumulated.Groups[1].Value + "M";
                period = null;
            }
            else if (quarter) period = FinancialPeriodType.Quarterly;
            else if (period == FinancialPeriodType.Ttm && text.Length > 0 &&
                !Has(text, @"\b(TTM|LTM|12\s*(?:M|meses|months)|doze meses)\b"))
                return Exclude("UnconfirmedTtm");
        }
        if (Has(text, "regulat[oó]ri|regulatory")) metric += ".Regulatory";
        if (Has(text, @"n[ãa]o recorrente|non.recurring")) metric += ".NonRecurring";
        else if (Has(text, "recorrente|recurring")) metric += ".Recurring";
        if (Has(text, "ajustad[ao]|adjusted")) metric += ".Adjusted";
        if (Has(text, "sem eventos exclusivos")) metric += ".ExcludingSpecialItems";
        if (Has(text, "atribu[ií]vel aos acionistas|[-–]\\s*acionistas\\b")) metric += ".Attributable";
        if (Has(text, "individual|controladora|standalone")) metric += ".Individual";
        else if (Has(text, "consolidad|consolidated")) metric += ".Consolidated";
        return fact with { Metric = metric, PeriodType = period, OriginalMetric = fact.Metric, OriginalPeriod = fact.PeriodType };
    }

    // A rounded amount is compatible only when the quoted number and scale reproduce it.
    public static decimal Precision(MetricEvidence fact)
    {
        if (fact.SourceType != MetricEvidenceSourceType.Document || fact.Unit != "currency") return 0;
        var match = Regex.Match(fact.SourceReference ?? "",
            @"R\$\s*(\d+(?:\.\d{3})*)(?:,(\d{1,8}))?\s*(bi|bilh[ãõ][oe]s?|milh[ãõ][oe]s?|MM|mil)\b", RegexOptions.IgnoreCase);
        if (!match.Success || fact.Currency != "BRL") return 0;
        var scale = match.Groups[3].Value.ToLowerInvariant() switch
        {
            "mil" => 1000m, var unit when unit.StartsWith("bi", StringComparison.Ordinal) => 1000000000m, _ => 1000000m
        };
        var fraction = match.Groups[2].Value;
        var digits = match.Groups[1].Value.Replace(".", "") + fraction;
        var step = scale / (decimal)Math.Pow(10, fraction.Length);
        return decimal.TryParse(digits, CultureInfo.InvariantCulture, out var value) && value == fact.Value / step ? step : 0;
    }
}
