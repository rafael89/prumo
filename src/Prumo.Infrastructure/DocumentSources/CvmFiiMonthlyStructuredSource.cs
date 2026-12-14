using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Prumo.Domain.Enums;

namespace Prumo.Infrastructure.DocumentSources;

public sealed record CvmFiiStructuredAsset(string Ticker, string? Cnpj, AssetType AssetType);

public sealed record CvmFiiMonthlyRecord(
    string FundClassCnpj,
    DateOnly ReferenceDate,
    int SourceVersion,
    decimal? NetAssetValue,
    decimal? NavPerShare,
    decimal? Cash,
    string SourceReference,
    string SchemaVersion,
    string Fingerprint);

public sealed record CvmFiiMonthlySourceDiagnostics(string Url, int ActiveRows, int ComplementRows, int RawRows, int MatchedRows);

public sealed class CvmFiiMonthlyStructuredSource
{
    public const string SchemaVersion = "cvm-fii-inf-mensal-v2026-01";
    private readonly HttpClient httpClient;
    private readonly CvmFnetOptions options;
    public CvmFiiMonthlySourceDiagnostics Diagnostics { get; private set; } = new(string.Empty, 0, 0, 0, 0);

    public CvmFiiMonthlyStructuredSource(HttpClient httpClient, Microsoft.Extensions.Options.IOptions<CvmFnetOptions> options)
    {
        this.httpClient = httpClient;
        this.options = options.Value;
    }

    public async Task<IReadOnlyList<CvmFiiMonthlyRecord>> FindAsync(IReadOnlyCollection<CvmFiiStructuredAsset> assets, CancellationToken cancellationToken = default)
    {
        var year = DateTimeOffset.UtcNow.Year;
        var url = string.Format(CultureInfo.InvariantCulture, options.InformeMensalFiiUrlTemplate, year);
        var cnpjs = assets.Where(x => x.AssetType == AssetType.Fii)
            .Select(x => NormalizeCnpj(x.Cnpj)).Where(x => x.Length == 14).ToHashSet();
        if (cnpjs.Count == 0) { Diagnostics = new(url, 0, 0, 0, 0); return Array.Empty<CvmFiiMonthlyRecord>(); }

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var archive = await ZipArchive.CreateAsync(content, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        var records = ParseZip(archive, cnpjs, url, out var activeRows, out var complementRows, cancellationToken);
        Diagnostics = new(url, activeRows, complementRows, activeRows + complementRows, records.Count);
        return records;
    }

    public static IReadOnlyList<CvmFiiMonthlyRecord> ParseZip(byte[] content, IReadOnlySet<string> cnpjs, string sourceReference)
    {
        using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
        return ParseZip(archive, cnpjs, sourceReference, out _, out _, CancellationToken.None);
    }

    private static IReadOnlyList<CvmFiiMonthlyRecord> ParseZip(ZipArchive archive, IReadOnlySet<string> cnpjs,
        string sourceReference, out int activeRowCount, out int complementRowCount, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<(string Cnpj, DateOnly Date, int Version), MutableRow>();
        activeRowCount = ReadCsv("inf_mensal_fii_ativo_passivo_");
        complementRowCount = ReadCsv("inf_mensal_fii_complemento_");

        return rows.Values.Select(row =>
        {
            var payload = $"{row.Cnpj}|{row.Date:yyyy-MM-dd}|{row.SourceVersion}|{row.NetAssetValue?.ToString(CultureInfo.InvariantCulture)}|{row.NavPerShare?.ToString(CultureInfo.InvariantCulture)}|{row.Cash?.ToString(CultureInfo.InvariantCulture)}";
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
            return new CvmFiiMonthlyRecord(row.Cnpj, row.Date, row.SourceVersion, row.NetAssetValue, row.NavPerShare, row.Cash,
                $"{sourceReference}#cnpj={row.Cnpj}&referenceDate={row.Date:yyyy-MM-dd}&version={row.SourceVersion}", SchemaVersion, fingerprint);
        }).OrderBy(x => x.FundClassCnpj).ThenBy(x => x.ReferenceDate).ThenBy(x => x.SourceVersion).ToArray();

        int ReadCsv(string prefix)
        {
            var entry = archive.Entries.FirstOrDefault(x => x.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && x.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Arquivo CVM não encontrado: {prefix}");
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8, true);
            List<string>? headers = null;
            var count = 0;
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length == 0) continue;
                if (headers is null)
                {
                    headers = ParseLine(line);
                    continue;
                }

                count++;
                var row = new CsvRow(headers, ParseLine(line));
                var cnpj = NormalizeCnpj(row.Get("CNPJ_Fundo_Classe"));
                if (!cnpjs.Contains(cnpj) || !DateOnly.TryParseExact(row.Get("Data_Referencia"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                var version = ParseInt(row.Get("Versao"));
                var key = (cnpj, date, version);
                if (!rows.TryGetValue(key, out var target)) rows[key] = target = new(cnpj, date, version);
                target.NetAssetValue ??= ParseDecimal(row.Get("Patrimonio_Liquido"));
                target.NavPerShare ??= ParseDecimal(row.Get("Valor_Patrimonial_Cotas"));
                target.Cash ??= ParseDecimal(row.Get("Disponibilidades"));
            }
            return count;
        }
    }

    private static List<string> ParseLine(string line)
    {
        var fields = new List<string>(); var value = new StringBuilder(); var quoted = false;
        foreach (var character in line)
        {
            if (character == '"') quoted = !quoted;
            else if (character == ';' && !quoted) { fields.Add(value.ToString()); value.Clear(); }
            else value.Append(character);
        }
        fields.Add(value.ToString());
        return fields;
    }

    private static decimal? ParseDecimal(string? value) => decimal.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static int ParseInt(string? value) => int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0;
    private static string NormalizeCnpj(string? value) => new((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private sealed class MutableRow(string cnpj, DateOnly date, int sourceVersion)
    {
        public string Cnpj { get; } = cnpj;
        public DateOnly Date { get; } = date;
        public int SourceVersion { get; set; } = sourceVersion;
        public decimal? NetAssetValue { get; set; }
        public decimal? NavPerShare { get; set; }
        public decimal? Cash { get; set; }
    }

    private sealed class CsvRow(IReadOnlyList<string> headers, IReadOnlyList<string> values)
    {
        public string? Get(string name)
        {
            for (var i = 0; i < headers.Count; i++)
                if (string.Equals(headers[i].Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return i < values.Count ? values[i] : null;
            return null;
        }
    }
}
