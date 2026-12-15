using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prumo.Application.Abstractions;
using Prumo.Application.Documents;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Documents;
using Prumo.Infrastructure.Logging;

namespace Prumo.Infrastructure.DocumentSources;

public sealed class CvmFnetDocumentSource : IDocumentSource
{
    private readonly HttpClient httpClient;
    private readonly CvmFnetOptions options;
    private readonly ILogger<CvmFnetDocumentSource> logger;

    public CvmFnetDocumentSource(
        HttpClient httpClient,
        IOptions<CvmFnetOptions> options,
        ILogger<CvmFnetDocumentSource> logger)
    {
        this.httpClient = httpClient;
        this.options = options.Value;
        this.logger = logger;
    }

    public string Name => "CVM/FNET";

    public async Task<IReadOnlyList<DocumentCandidate>> FindAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken = default)
        => await FindAsync(tickers.Select(ticker => new DocumentSourceAsset(ticker, null)).ToArray(), cancellationToken);

    public async Task<IReadOnlyList<DocumentCandidate>> FindAsync(IReadOnlyCollection<DocumentSourceAsset> assets, CancellationToken cancellationToken = default)
        => await FindAsync(assets, null, null, cancellationToken);

    public async Task<IReadOnlyList<DocumentCandidate>> FindAsync(
        IReadOnlyCollection<DocumentSourceAsset> assets,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
        => await FindAsync(assets, (DateTimeOffset?)from, (DateTimeOffset?)to, cancellationToken);

    private async Task<IReadOnlyList<DocumentCandidate>> FindAsync(
        IReadOnlyCollection<DocumentSourceAsset> assets,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken)
    {
        if (assets.Count == 0)
        {
            return Array.Empty<DocumentCandidate>();
        }

        var lastYear = (to ?? DateTimeOffset.UtcNow).Year;
        var firstYear = from?.Year ?? lastYear;
        var candidates = new List<DocumentCandidate>();
        var directFailureWarnings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in assets.GroupBy(asset => asset.AssetClass == AssetClass.BrazilianStock))
        {
            var isStock = group.Key;
            var groupAssets = new List<(DocumentSourceAsset Asset, string Cnpj)>();
            foreach (var asset in group)
            {
                var cnpj = asset.Cnpj;
                if (string.IsNullOrWhiteSpace(cnpj)) options.CnpjPorTicker.TryGetValue(asset.Ticker, out cnpj);
                if (string.IsNullOrWhiteSpace(cnpj))
                {
                    logger.LogWarning("Ticker {Ticker} descartado: não há CNPJ CVM configurado", asset.Ticker);
                    continue;
                }
                groupAssets.Add((asset, NormalizeCnpj(cnpj)));
            }
            if (groupAssets.Count == 0) continue;
            var cnpjs = groupAssets.Select(item => item.Cnpj).ToHashSet(StringComparer.Ordinal);
            var template = isStock ? options.CompanhiasIpeUrlTemplate : options.DocumentosEventuaisUrlTemplate;
            var archiveRecords = new List<CvmDocumentRecord>();
            var csvAvailable = false;
            for (var year = firstYear; year <= lastYear; year++)
            {
                var uri = string.Format(CultureInfo.InvariantCulture, template, year);
                logger.LogInformation("Consultando recurso CVM {ResourceUrl} para {TickerCount} ativo(s)", uri, groupAssets.Count);
                try
                {
                    using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var (records, total) = isStock
                        ? await ParseZipCsvAsync(content, cnpjs, cancellationToken)
                        : await ParseCsvAsync(content, cnpjs, cancellationToken);
                    archiveRecords.AddRange(records);
                    csvAvailable = true;
                    logger.LogInformation("Recurso CVM {ResourceUrl} retornou {RecordCount} registro(s)", uri, total);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                {
                    if (exception is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
                        logger.LogWarning(exception, "Arquivo anual CVM indisponível; continuando pela consulta direta: {RequestUrl}", uri);

                    // CVM publishes the annual archive only after the year has
                    // progressed. Recent documents can still be obtained from
                    // the direct ENET/FNET endpoints below.
                    logger.LogInformation("Arquivo anual CVM ainda não publicado; continuando pela consulta direta: {RequestUrl}", uri);
                }
            }

            var recordsByIssuer = archiveRecords.ToLookup(record => record.Cnpj);
            try
            {
                foreach (var (asset, normalizedCnpj) in groupAssets)
                {
                    var tickerRecords = recordsByIssuer[normalizedCnpj].ToList();
                    if (isStock && options.EnetDirectDiscoveryEnabled)
                    {
                        var directRecords = await FindRecentEnetRecordsAsync(asset, normalizedCnpj, from, to, cancellationToken, directFailureWarnings);
                        tickerRecords.AddRange(directRecords);
                    }
                    if (!isStock && options.FnetDirectDiscoveryEnabled)
                    {
                        var directRecords = await FindRecentFnetRecordsAsync(asset, normalizedCnpj, from, to, cancellationToken, directFailureWarnings, csvAvailable);
                        tickerRecords.AddRange(directRecords);
                    }
                    logger.LogInformation("Recurso CVM mapeou {RecordCount} registro(s) para o ticker {Ticker}", tickerRecords.Count, asset.Ticker);

                    foreach (var record in tickerRecords)
                    {
                        var documentUrl = record.LinkArquivo?.Trim();
                        if (string.IsNullOrWhiteSpace(documentUrl) || !TryParseDate(record.DataRecebimento ?? record.DataCompetencia, out var publishedAt))
                        {
                            logger.LogWarning("Registro CVM descartado para {Ticker}: URL ou data inválida, identificador={DocumentId}", asset.Ticker, record.IdDocumento);
                            continue;
                        }

                        candidates.Add(new DocumentCandidate(
                            asset.Ticker,
                            CvmDocumentTypeMapper.Map(record.Categoria, record.TipoDocumento, record.Especie),
                            publishedAt,
                            string.IsNullOrWhiteSpace(record.IdDocumento) ? record.NomeArquivo : record.IdDocumento,
                            ToOfficialViewerUrl(documentUrl),
                            ToFnetDownloadUrl(documentUrl),
                            record.Categoria,
                            record.TipoDocumento,
                            record.Especie));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Erro ao mapear os documentos da fonte {SourceName}", Name);
                throw;
            }
        }

        logger.LogInformation("Fonte {SourceName} criou {CandidateCount} candidato(s)", Name, candidates.Count);
        return candidates;
    }

    private async Task<IReadOnlyList<CvmDocumentRecord>> FindRecentEnetRecordsAsync(DocumentSourceAsset asset, string normalizedCnpj, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct, ISet<string> directFailureWarnings)
    {
        if (normalizedCnpj.Length != 14) return Array.Empty<CvmDocumentRecord>();
        try
        {
            var companyCode = await ResolveEnetCompanyCodeAsync(normalizedCnpj, ct);
            if (string.IsNullOrWhiteSpace(companyCode)) return Array.Empty<CvmDocumentRecord>();
            var now = to ?? DateTimeOffset.UtcNow;
            var queryFrom = from ?? now.AddDays(-Math.Max(1, options.EnetDirectLookbackDays));
            var body = new
            {
                dataDe = queryFrom.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                dataAte = now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                empresa = companyCode, setorAtividade = "-1", categoriaEmissor = "-1", situacaoEmissor = "-1",
                tipoParticipante = "-1", dataReferencia = "", categoria = "IPE_-1_-1_-1", periodo = "2",
                horaIni = "", horaFim = "", palavraChave = "", ultimaDtRef = "false", tipoEmpresa = "0", token = "", versaoCaptcha = ""
            };
            using var response = await httpClient.PostAsJsonAsync($"{options.EnetConsultaUrl}/ListarDocumentos", body, ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            if (!json.RootElement.TryGetProperty("d", out var result) || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("dados", out var data) || data.ValueKind != JsonValueKind.String
                || result.TryGetProperty("SolicitarCaptcha", out var captcha) && string.Equals(captcha.GetString(), "S", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<CvmDocumentRecord>();

            var cutoff = queryFrom;
            var records = new List<CvmDocumentRecord>();
            foreach (var row in (data.GetString() ?? string.Empty).Split("&*", StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = row.Split("$&");
                if (fields.Length < 11 || !TryParseEnetDate(fields[6], out var delivered) || delivered < cutoff || delivered > now.AddMinutes(5)) continue;
                if (fields[7].StartsWith("C", StringComparison.OrdinalIgnoreCase)) continue;
                var action = fields[10];
                var match = System.Text.RegularExpressions.Regex.Match(action, "OpenDownloadDocumentos\\(([^)]*)\\)");
                if (!match.Success) continue;
                var parameters = match.Groups[1].Value.Split(',').Select(value => value.Trim().Trim('\'', '"')).ToArray();
                if (parameters.Length < 4) continue;
                var protocol = parameters[2];
                var sequence = parameters[0];
                var version = parameters[1];
                var type = parameters[3];
                var download = $"https://www.rad.cvm.gov.br/ENETCONSULTA/frmDownloadDocumento.aspx?Tela=ext&numSequencia={Uri.EscapeDataString(sequence)}&numVersao={Uri.EscapeDataString(version)}&numProtocolo={Uri.EscapeDataString(protocol)}&descTipo={Uri.EscapeDataString(type)}&CodigoInstituicao=1";
                records.Add(new CvmDocumentRecord(normalizedCnpj, fields[5], fields[6], fields[3], fields[2], fields[4], null, protocol, download));
            }
            logger.LogInformation("ENET direto mapeou {RecordCount} documento(s) recentes para {Ticker}", records.Count, asset.Ticker);
            return records;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException exception)
        {
            if (directFailureWarnings.Add($"ENET:http:{(int?)exception.StatusCode ?? 0}"))
                logger.LogDebug("ENET direto indisponível; mantendo descoberta pelo IPE (primeiro ticker afetado: {Ticker}, HTTP {StatusCode})", asset.Ticker, (int?)exception.StatusCode ?? 0);
            return Array.Empty<CvmDocumentRecord>();
        }
        catch (JsonException)
        {
            if (directFailureWarnings.Add("ENET:json"))
                logger.LogDebug("ENET direto retornou uma resposta inválida; mantendo descoberta pelo IPE (primeiro ticker afetado: {Ticker})", asset.Ticker);
            return Array.Empty<CvmDocumentRecord>();
        }
        catch (Exception exception)
        {
            if (directFailureWarnings.Add("ENET:other"))
                logger.LogDebug(exception, "ENET direto indisponível; mantendo descoberta pelo IPE (primeiro ticker afetado: {Ticker})", asset.Ticker);
            return Array.Empty<CvmDocumentRecord>();
        }
    }

    private async Task<string?> ResolveEnetCompanyCodeAsync(string cnpj, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"{options.EnetConsultaUrl}/ConsultarCompanhiaAbertaCNPJ", new { cnpj }, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        var value = json.RootElement.TryGetProperty("d", out var result) ? result.GetString() : null;
        var match = value is null ? null : System.Text.RegularExpressions.Regex.Match(value, "(?:^|,)C_([0-9]+)");
        return match?.Success == true ? match.Groups[1].Value : null;
    }

    private static bool TryParseEnetDate(string? value, out DateTimeOffset date)
        => DateTimeOffset.TryParseExact(value?.Trim(), new[] { "dd/MM/yyyy HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);

    private async Task<IReadOnlyList<CvmDocumentRecord>> FindRecentFnetRecordsAsync(DocumentSourceAsset asset, string normalizedCnpj, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct, ISet<string> directFailureWarnings, bool csvAvailable)
    {
        if (normalizedCnpj.Length != 14) return Array.Empty<CvmDocumentRecord>();

        var upperBound = to ?? DateTimeOffset.UtcNow;
        var cutoff = from ?? upperBound.AddDays(-Math.Max(1, options.FnetDirectLookbackDays));
        var records = new List<CvmDocumentRecord>();
        try
        {
            // FNET establishes the session used by the grid when its manager
            // page is opened. Without this request the JSON endpoint may
            // return the upstream WAF page instead of the grid payload.
            using var managerResponse = await SendFnetWithRetryAsync(() =>
            {
                var managerRequest = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{options.FnetManagerUrl}?cnpjFundo={Uri.EscapeDataString(normalizedCnpj)}");
                managerRequest.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                managerRequest.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0 Safari/537.36");
                return managerRequest;
            }, ct);
            managerResponse.EnsureSuccessStatusCode();

            var pageSize = 100;
            var start = 0;
            var pageCount = 0;
            int? recordsTotal = null;
            var pageSignatures = new HashSet<string>(StringComparer.Ordinal);
            var documentIds = new HashSet<string>(StringComparer.Ordinal);

            while (true)
            {
                if (pageCount++ >= 1000)
                    throw new InvalidOperationException("Paginação FNET excedeu o limite defensivo de páginas.");

                using var response = await SendFnetWithRetryAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, BuildFnetDocumentsUrl(normalizedCnpj, from, to, start, pageSize));
                    request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    request.Headers.TryAddWithoutValidation("Referer", $"{options.FnetManagerUrl}?cnpjFundo={normalizedCnpj}");
                    request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0 Safari/537.36");
                    return request;
                }, ct);
                response.EnsureSuccessStatusCode();
                await using var pageStream = await response.Content.ReadAsStreamAsync(ct);
                using var pageJson = await JsonDocument.ParseAsync(pageStream, cancellationToken: ct);
                if (!TryGetArray(pageJson.RootElement, "data", out var pageData)
                    && !TryGetArray(pageJson.RootElement, "aaData", out pageData))
                {
                    if (start == 0) return Array.Empty<CvmDocumentRecord>();
                    logger.LogWarning("FNET retornou uma página sem dados em s={Start}; encerrando paginação após {RecordCount} registro(s).", start, records.Count);
                    break;
                }

                if (start == 0)
                {
                    recordsTotal = ReadInt(pageJson.RootElement, "recordsTotal");
                    if (!recordsTotal.HasValue)
                        logger.LogWarning("FNET não informou recordsTotal; usando tamanho das páginas para encerrar a paginação.");
                }

                var pageSignature = pageData.GetRawText();
                if (!pageSignatures.Add(pageSignature))
                {
                    logger.LogWarning("FNET repetiu a página s={Start}; encerrando paginação defensivamente após {RecordCount} registro(s).", start, records.Count);
                    break;
                }

                var pageCountReturned = pageData.GetArrayLength();
                foreach (var item in pageData.EnumerateArray())
                {
                    var id = ReadString(item, "id");
                    var delivered = ReadString(item, "dataEntrega");
                    var reference = ReadString(item, "dataReferencia");
                    if (string.IsNullOrWhiteSpace(id) || !documentIds.Add(id)) continue;
                    if (ReadString(item, "status")?.StartsWith("C", StringComparison.OrdinalIgnoreCase) == true) continue;

                    records.Add(new CvmDocumentRecord(
                        normalizedCnpj,
                        reference,
                        delivered,
                        ReadString(item, "tipoDocumento"),
                        ReadString(item, "categoriaDocumento"),
                        ReadString(item, "especieDocumento"),
                        null,
                        id,
                        $"https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id={Uri.EscapeDataString(id)}&cvm=true"));
                }

                start += pageCountReturned;
                if (pageCountReturned == 0 && recordsTotal.HasValue && start < recordsTotal.Value)
                    logger.LogWarning("FNET retornou página vazia antes de recordsTotal: s={Start}, cobertos={Covered}, total={Total}.", start, start, recordsTotal.Value);
                if (pageCountReturned == 0
                    || recordsTotal.HasValue && start >= recordsTotal.Value
                    || pageCountReturned < pageSize)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException exception)
        {
            if (directFailureWarnings.Add($"FNET:http:{(int?)exception.StatusCode ?? 0}"))
            {
                if (csvAvailable && DocumentDownloadRetryPolicy.IsTemporaryOutage(exception.StatusCode))
                {
                    var level = (int?)exception.StatusCode == 520 ? LogLevel.Information : LogLevel.Warning;
                    logger.Log(level, DocumentLogEvents.AutomaticRecovery, exception, "FNET direto indisponível; CSV consultado com sucesso, preservando páginas já obtidas (primeiro ticker afetado: {Ticker}, HTTP {StatusCode})", asset.Ticker, (int?)exception.StatusCode);
                }
                else
                    logger.LogWarning(exception, "FNET direto indisponível; CSV disponível: {CsvAvailable}; preservando páginas já obtidas (primeiro ticker afetado: {Ticker}, HTTP {StatusCode})", csvAvailable, asset.Ticker, (int?)exception.StatusCode ?? 0);
            }
        }
        catch (JsonException)
        {
            if (directFailureWarnings.Add("FNET:json"))
                logger.LogDebug("FNET direto retornou uma resposta não-JSON; mantendo descoberta pelo CSV (primeiro ticker afetado: {Ticker})", asset.Ticker);
        }
        catch (Exception exception)
        {
            // The public FNET grid is protected by an upstream WAF in some
            // environments. Its failure must not interrupt the reliable CVM
            // CSV discovery path.
            if (directFailureWarnings.Add("FNET:other"))
                logger.LogDebug(exception, "FNET direto indisponível; mantendo descoberta pelo CSV (primeiro ticker afetado: {Ticker})", asset.Ticker);
        }

        records = records
            .Where(record => TryParseFnetDate(record.DataRecebimento, out var publishedAt)
                && publishedAt >= cutoff
                && publishedAt <= upperBound.AddMinutes(5))
            .ToList();
        logger.LogInformation("FNET direto mapeou {RecordCount} documento(s) recentes para {Ticker}", records.Count, asset.Ticker);
        return records;
    }

    private async Task<HttpResponseMessage> SendFnetWithRetryAsync(Func<HttpRequestMessage> createRequest, CancellationToken ct)
    {
        // Retry only the recurring 520 response, with a fresh request each time.
        // Keep retries bounded so the CSV fallback remains promptly available.
        for (var attempt = 0; ; attempt++)
        {
            using var request = createRequest();
            var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode != 520 || attempt >= 2)
                return response;

            response.Dispose();
            logger.LogDebug("FNET retornou HTTP 520; retentativa {RetryAttempt} de 2", attempt + 1);
            await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
        }
    }

    private string BuildFnetDocumentsUrl(string cnpj, DateTimeOffset? from = null, DateTimeOffset? to = null, int start = 0, int pageSize = 100)
    {
        var query = new Dictionary<string, string>
        {
            // The public FNET endpoint uses its legacy paging names (d/s/l),
            // rather than the DataTables names (draw/start/length).
            ["d"] = "0", ["s"] = start.ToString(CultureInfo.InvariantCulture), ["l"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["tipoFundo"] = "1", ["cnpj"] = cnpj, ["cnpjFundo"] = cnpj,
            ["idCategoriaDocumento"] = "0", ["idTipoDocumento"] = "0", ["idEspecieDocumento"] = "0",
            ["situacao"] = "", ["dataReferencia"] = "",
            ["isSession"] = "true", ["paginaCertificados"] = "false"
        };
        return options.FnetDocumentsUrl + "?" + string.Join("&", query.Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"));
    }

    private static bool TryGetArray(JsonElement element, string property, out JsonElement value)
    {
        foreach (var candidate in element.EnumerateObject())
        {
            if (string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase)
                && candidate.Value.ValueKind == JsonValueKind.Array)
            {
                value = candidate.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement item, string property)
    {
        var value = item.EnumerateObject()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase)).Value;
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : value.ToString().Trim();
    }

    private static int? ReadInt(JsonElement item, string property)
    {
        var value = item.EnumerateObject()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase)).Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number >= 0 ? number : null;
        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            && number >= 0
            ? number
            : null;
    }

    private static bool TryParseFnetDate(string? value, out DateTimeOffset date)
        => DateTimeOffset.TryParseExact(value?.Trim(), new[]
        {
            "dd/MM/yyyy HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy",
            "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"
        }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);

    private static async Task<(List<CvmDocumentRecord> Records, int Total)> ParseZipCsvAsync(
        Stream content, IReadOnlySet<string> cnpjs, CancellationToken cancellationToken)
    {
        using var archive = await ZipArchive.CreateAsync(content, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        var entry = archive.Entries.FirstOrDefault(item => item.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("O pacote IPE da CVM não contém um CSV.");
        using var csv = entry.Open();
        return await ParseCsvAsync(csv, cnpjs, cancellationToken);
    }

    private static async Task<(List<CvmDocumentRecord> Records, int Total)> ParseCsvAsync(
        Stream content, IReadOnlySet<string> cnpjs, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(content, Encoding.Latin1, leaveOpen: true);
        string? header;
        do { header = await reader.ReadLineAsync(cancellationToken); } while (header == "");
        if (header is null) return ([], 0);

        var headers = ParseCsvLine(header);
        var index = headers
            .Select((header, position) => new { Header = header.Trim(), position })
            .ToDictionary(item => item.Header, item => item.position, StringComparer.OrdinalIgnoreCase);

        var records = new List<CvmDocumentRecord>();
        var total = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0) continue;
            total++;
            var fields = ParseCsvLine(line);
            var cnpj = NormalizeCnpj(GetAny(fields, index, "CNPJ_FUNDO_CLASSE", "CNPJ_Companhia", "CNPJ_COMPANHIA"));
            if (!cnpjs.Contains(cnpj)) continue;

            records.Add(new CvmDocumentRecord(cnpj,
                GetAny(fields, index, "DT_COMPTC", "Data_Referencia"),
                GetAny(fields, index, "DT_RECEB", "Data_Entrega"),
                GetAny(fields, index, "TP_DOC", "Tipo", "TIPO"),
                GetAny(fields, index, "CATEGORIA", "CATEGORIA_DOCUMENTO", "DS_CATEGORIA", "Categoria"),
                GetAny(fields, index, "ESPECIE", "ESPECIE_DOCUMENTO", "TP_ESPECIE", "DS_ESPECIE", "Especie"),
                GetAny(fields, index, "NM_ARQ", "Nome_Arquivo"),
                GetAny(fields, index, "ID_DOC", "Protocolo_Entrega", "ID_DOCUMENTO"),
                GetAny(fields, index, "LINK_ARQ", "Link_Download")));
        }
        return (records, total);
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            if (character == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    value.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ';' && !quoted)
            {
                fields.Add(value.ToString());
                value.Clear();
            }
            else
            {
                value.Append(character);
            }
        }
        fields.Add(value.ToString());
        return fields;
    }

    private static string? Get(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> index, string name) =>
        index.TryGetValue(name, out var position) && position < fields.Count ? fields[position] : null;

    private static string? GetAny(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> index, params string[] names) =>
        names.Select(name => Get(fields, index, name)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string NormalizeCnpj(string? value) =>
        new string((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static string ToOfficialViewerUrl(string documentUrl)
    {
        if (!Uri.TryCreate(documentUrl, UriKind.Absolute, out var uri)
            || !uri.Host.Contains("fnet.bmfbovespa.com.br", StringComparison.OrdinalIgnoreCase)) return documentUrl;

        var id = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(parameter => parameter.Split('=', 2))
            .Where(parameter => parameter.Length == 2 && string.Equals(parameter[0], "id", StringComparison.OrdinalIgnoreCase))
            .Select(parameter => Uri.UnescapeDataString(parameter[1]))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(id)
            ? documentUrl
            : $"https://fnet.bmfbovespa.com.br/fnet/publico/exibirDocumento?id={Uri.EscapeDataString(id)}&cvm=true";
    }

    private static string ToFnetDownloadUrl(string documentUrl)
    {
        if (!Uri.TryCreate(documentUrl, UriKind.Absolute, out var uri)
            || !uri.Host.Contains("fnet.bmfbovespa.com.br", StringComparison.OrdinalIgnoreCase)) return documentUrl;

        var id = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(parameter => parameter.Split('=', 2))
            .Where(parameter => parameter.Length == 2 && string.Equals(parameter[0], "id", StringComparison.OrdinalIgnoreCase))
            .Select(parameter => Uri.UnescapeDataString(parameter[1]))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(id)
            ? documentUrl
            : $"https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id={Uri.EscapeDataString(id)}&cvm=true";
    }

    private static bool TryParseDate(string? value, out DateTimeOffset date)
    {
        return DateTimeOffset.TryParseExact(value?.Trim(), new[] { "dd/MM/yyyy", "yyyy-MM-dd", "dd/MM/yyyy HH:mm", "dd/MM/yyyy HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);
    }

    internal static class CvmDocumentTypeMapper
    {
        public static DocumentType Map(string? category, string? type, string? species) =>
            DocumentClassificationPolicy.Map(category, type, species);
    }

    private sealed record CvmDocumentRecord(string? Cnpj, string? DataCompetencia, string? DataRecebimento, string? TipoDocumento, string? Categoria, string? Especie, string? NomeArquivo, string? IdDocumento, string? LinkArquivo);
}
