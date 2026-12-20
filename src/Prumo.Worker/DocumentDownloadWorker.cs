using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using Prumo.Application.Abstractions;
using Prumo.Application.Documents;
using Prumo.Application.PortfolioImports;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;
using Prumo.Infrastructure.Documents;
using Prumo.Infrastructure.Logging;

namespace Prumo.Worker;

public sealed class DocumentDownloadWorker : BackgroundService
{
    private const long MaxDocumentBytes = 50 * 1024 * 1024;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly JobProcessingOptions options;
    private readonly ILogger<DocumentDownloadWorker> logger;
    private readonly WorkerMetrics metrics;
    private readonly DocumentRetentionOptions retention;

    public DocumentDownloadWorker(IServiceScopeFactory scopeFactory, IHttpClientFactory httpClientFactory, IOptions<JobProcessingOptions> options, ILogger<DocumentDownloadWorker> logger, WorkerMetrics metrics, IOptions<DocumentRetentionOptions> retention)
    {
        this.scopeFactory = scopeFactory;
        this.httpClientFactory = httpClientFactory;
        this.options = options.Value;
        this.logger = logger;
        this.metrics = metrics;
        this.retention = retention.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Erro inesperado no polling de jobs");
                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }

    internal async Task ProcessNextAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PrumoDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>();
        var attemptLimit = Math.Max(options.MaxAttempts, DocumentDownloadRetryPolicy.MaxAttempts);
        var job = await queue.ReserveNextAsync(DateTimeOffset.UtcNow, options.Lease, attemptLimit, ProcessingJobType.DownloadDocument, cancellationToken);
        if (job is null)
        {
            metrics.SetBacklog(ProcessingJobType.DownloadDocument, 0);
            await Task.Delay(options.PollInterval, cancellationToken);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var backlog = await dbContext.ProcessingJobs.CountAsync(item => item.JobType == ProcessingJobType.DownloadDocument && item.Status == ProcessingJobStatus.Queued && item.AvailableAt <= DateTimeOffset.UtcNow, cancellationToken);
        metrics.SetBacklog(ProcessingJobType.DownloadDocument, backlog);

        try
        {
            if (job.Document is { } document && DocumentClassificationPolicy.GetAutomaticAnalysisIgnoredReason(
                document.SourceCategory, document.SourceType, document.SourceSpecies, document.SourceName, document.SourceIdentifier) is { } ignoredReason)
            {
                document.MarkIgnored(ignoredReason);
                job.Complete(DateTimeOffset.UtcNow);
                await dbContext.SaveChangesAsync(cancellationToken);
                metrics.RecordCompleted(ProcessingJobType.DownloadDocument, stopwatch.Elapsed);
                return;
            }

            if (job.Document is not null && !await HasActivePositionAsync(dbContext, job.Document.AssetId, cancellationToken))
            {
                job.Document.MarkIgnored("O ativo não possui posição positiva na carteira no momento do processamento.");
                job.Complete(DateTimeOffset.UtcNow);
                await dbContext.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Job de download {JobId} ignorado: ativo {AssetId} nao possui posicao positiva.", job.Id, job.Document.AssetId);
                metrics.RecordCompleted(ProcessingJobType.DownloadDocument, stopwatch.Elapsed);
                return;
            }

            await DownloadAsync(job, dbContext, scope.ServiceProvider.GetRequiredService<IFileStorage>(), cancellationToken);
            job.Document!.MarkWaitingProcessing();
            var analysisExists = await dbContext.DocumentAnalyses.AnyAsync(
                item => item.DocumentId == job.DocumentId,
                cancellationToken);
            var analysisJobActive = await dbContext.ProcessingJobs.AnyAsync(
                item => item.DocumentId == job.DocumentId
                    && item.JobType == ProcessingJobType.AnalyzeDocument
                    && (item.Status == ProcessingJobStatus.Queued || item.Status == ProcessingJobStatus.Processing),
                cancellationToken);
            if (!analysisExists && !analysisJobActive)
            {
                dbContext.ProcessingJobs.Add(new ProcessingJob(job.DocumentId, ProcessingJobType.AnalyzeDocument, DateTimeOffset.UtcNow.Add(DocumentAnalysisProcessor.BatchDelay)));
            }
            else if (analysisExists && !analysisJobActive)
            {
                // O documento já foi analisado anteriormente; a recuperação do PDF encerra o fluxo.
                job.Document.MarkProcessed();
            }
            job.Complete(DateTimeOffset.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (analysisExists && !analysisJobActive && job.Document is not null)
            {
                await ReleasePdfAfterExistingAnalysisAsync(job.Document, dbContext, scope.ServiceProvider.GetRequiredService<IFileStorage>(), cancellationToken);
            }
            logger.LogInformation("Job {JobId} concluído para documento {DocumentId}; duraçãoMs={DurationMs}; backlog={Backlog}", job.Id, job.DocumentId, stopwatch.Elapsed.TotalMilliseconds, backlog);
            metrics.RecordCompleted(ProcessingJobType.DownloadDocument, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Job {JobId} interrompido; será recuperado após expiração do lease", job.Id);
            throw;
        }
        catch (Exception exception)
        {
            metrics.RecordFailed(ProcessingJobType.DownloadDocument, stopwatch.Elapsed);
            dbContext.ChangeTracker.Clear();
            var persistedJob = await dbContext.ProcessingJobs.Include(item => item.Document).SingleOrDefaultAsync(item => item.Id == job.Id, cancellationToken);
            if (persistedJob is null || persistedJob.Status != ProcessingJobStatus.Processing)
            {
                logger.LogWarning(exception, "Job {JobId} não está disponível para retry após falha.", job.Id);
                return;
            }

            var outage = exception is TimeoutException { InnerException: OperationCanceledException or TimeoutException }
                || exception is HttpRequestException http && DocumentDownloadRetryPolicy.IsTemporaryOutage(http.StatusCode);
            var maxAttempts = outage ? DocumentDownloadRetryPolicy.MaxAttempts : options.MaxAttempts;
            var delay = outage ? DocumentDownloadRetryPolicy.DelayAfter(persistedJob.Attempts) : options.RetryDelay;
            var retry = persistedJob.Fail(DateTimeOffset.UtcNow, exception.Message, maxAttempts, delay);
            if (retry) persistedJob.Document?.MarkPendingDownload();
            else persistedJob.Document?.MarkError();
            await dbContext.SaveChangesAsync(cancellationToken);
            if (retry)
            {
                logger.LogWarning(DocumentLogEvents.AutomaticRecovery, exception, "Falha transitória no job {JobId}; retry=true; tentativa={Attempt}/{MaxAttempts}; próxima tentativa={RetryAt}", persistedJob.Id, persistedJob.Attempts, maxAttempts, persistedJob.AvailableAt);
            }
            else
            {
                logger.LogError(exception, "Tentativas esgotadas no job {JobId}; documento={DocumentId}; retry=false; tentativa={Attempt}", persistedJob.Id, persistedJob.DocumentId, persistedJob.Attempts);
            }
        }
    }

    private async Task ReleasePdfAfterExistingAnalysisAsync(Document document, PrumoDbContext dbContext, IFileStorage storage, CancellationToken cancellationToken)
    {
        if (!retention.DeletePdfAfterAnalysis || string.IsNullOrWhiteSpace(document.FilePath)) return;
        var assetClass = document.Asset?.AssetClass ?? await dbContext.Assets.Where(x => x.Id == document.AssetId)
            .Select(x => x.AssetClass).SingleAsync(cancellationToken);
        if (DocumentClassificationPolicy.MayReportDistribution(assetClass, document.DocumentType,
            document.SourceCategory, document.SourceType, document.SourceSpecies)) return;
        var path = document.FilePath;
        var shared = await dbContext.Documents.AsNoTracking().AnyAsync(item => item.Id != document.Id && item.FilePath == path, cancellationToken);
        if (!shared) await storage.DeleteAsync(path, cancellationToken);
        document.ReleaseStoredFile();
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task DownloadAsync(ProcessingJob job, PrumoDbContext dbContext, IFileStorage storage, CancellationToken cancellationToken)
    {
        if (job.Document is null || string.IsNullOrWhiteSpace(job.Document.DownloadUrl))
        {
            throw new InvalidOperationException("Documento sem URL de download.");
        }

        using var client = httpClientFactory.CreateClient("documents");
        var (payload, payloadKind) = await DownloadPayloadAsync(client, job.Document.Id, job.Document.DownloadUrl, cancellationToken);

        await using var content = new MemoryStream(payload, writable: false);
        var extension = payloadKind switch { DocumentPayloadKind.Xml => "xml", DocumentPayloadKind.Html => "html", _ => "pdf" };
        var storedFile = await storage.SaveAsync(job.Document.Id, content, extension, cancellationToken);
        var duplicate = await dbContext.Documents.AsNoTracking()
            .Where(document => document.Id != job.Document.Id && document.FileHash == storedFile.Hash && document.FilePath != null)
            .Select(document => document.FilePath)
            .FirstOrDefaultAsync(cancellationToken);
        if (duplicate is not null && File.Exists(duplicate))
        {
            await storage.DeleteAsync(storedFile.Path, cancellationToken);
            storedFile = new StoredFile(duplicate, storedFile.Hash);
            logger.LogInformation("Conteúdo duplicado por hash; documento {DocumentId} reutilizará {FilePath}.", job.Document.Id, duplicate);
        }
        job.Document.MarkDownloaded(storedFile.Path, storedFile.Hash);
    }

    internal async Task<(byte[] Payload, DocumentPayloadKind Kind)> DownloadPayloadAsync(
        HttpClient client, Guid documentId, string downloadUrl, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(client.Timeout);
        Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri);
        var consultationUrl = GetCvmConsultationUrl(uri);
        Exception? consultationTimeout = null;
        var stage = "cabeçalhos";
        try
        {
            if (consultationUrl is not null)
            {
                try
                {
                    return await ConsultCvmAsync(client, documentId, consultationUrl, deadline.Token);
                }
                catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TimeoutException or OperationCanceledException)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (exception is OperationCanceledException or TimeoutException) consultationTimeout = exception;
                    logger.LogDebug(exception, "Consulta CVM indisponível, tentando o endereço publicado para {DocumentId}.", documentId);
                }
            }

            using var response = await SendPublishedDownloadAsync(client, documentId, downloadUrl, uri, deadline.Token);
            stage = "corpo";
            return await ReadDocumentPayloadAsync(response, documentId, uri, deadline.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"O download do documento excedeu o tempo limite. documento={documentId}; host={uri?.Host}; rota={uri?.AbsolutePath}; etapa={stage}", exception);
        }
        catch (Exception exception) when (consultationTimeout is not null
            && exception is InvalidDataException or HttpRequestException { StatusCode: null })
        {
            // A login page or broken transfer at the published URL must not hide a consultation timeout.
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"O download do documento excedeu o tempo limite. documento={documentId}; host={uri?.Host}; rota={consultationUrl?.AbsolutePath}; etapa=consulta; falha no endereço publicado={exception.GetType().Name}", consultationTimeout);
        }
    }

    private async Task<(byte[] Payload, DocumentPayloadKind Kind)> ConsultCvmAsync(
        HttpClient client, Guid documentId, Uri consultationUrl, CancellationToken cancellationToken)
    {
        // Reserve half the overall deadline for the published URL, even if the consultation body stalls.
        using var consultationDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan)
            consultationDeadline.CancelAfter(client.Timeout / 2);
        using var request = new HttpRequestMessage(HttpMethod.Get, consultationUrl);
        using var consultation = await SendForHeadersAsync(client, request, consultationDeadline.Token);
        consultation.EnsureSuccessStatusCode();
        return await ReadDocumentPayloadAsync(consultation, documentId, consultationUrl, consultationDeadline.Token);
    }

    private async Task<HttpResponseMessage> SendForHeadersAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headers.CancelAfter(options.DownloadHeadersTimeout);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
    }

    private static async Task<(byte[] Payload, DocumentPayloadKind Kind)> ReadDocumentPayloadAsync(
        HttpResponseMessage response, Guid documentId, Uri? requestedUri, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxDocumentBytes)
            throw new InvalidDataException("O documento excede o limite de 50 MiB.");

        await response.Content.LoadIntoBufferAsync(MaxDocumentBytes, cancellationToken);
        var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (DocumentPayloadDetector.TryDetect(payload, contentType, out var kind)) return (payload, kind);

        var responseUri = response.RequestMessage?.RequestUri ?? requestedUri;
        if (IsOfficialDocumentUrl(requestedUri) && IsOfficialDocumentUrl(responseUri)
            && OfficialCvmHtmlExtractor.TryExtract(payload, out _))
            return (payload, DocumentPayloadKind.Html);

        throw new InvalidDataException($"Download do documento não retornou PDF/XML/HTML oficial válido; documento={documentId}; host={responseUri?.Host}; rota={responseUri?.AbsolutePath}; HTTP {(int)response.StatusCode}; contentType={contentType ?? "<ausente>"}; bytes={payload.Length}");
    }

    private static bool IsOfficialDocumentUrl(Uri? uri) =>
        uri is not null && !uri.AbsolutePath.EndsWith("/Shared/Login.aspx", StringComparison.OrdinalIgnoreCase)
            && (OfficialCvmHtmlExtractor.IsOfficialCvmUrl(uri) || OfficialCvmHtmlExtractor.IsOfficialFnetUrl(uri));

    private async Task<HttpResponseMessage> SendPublishedDownloadAsync(
        HttpClient client, Guid documentId, string downloadUrl, Uri? uri, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            if (uri is not null && string.Equals(uri.Host, "fnet.bmfbovespa.com.br", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("Accept", "application/pdf,application/octet-stream,*/*");
                request.Headers.TryAddWithoutValidation("Referer", $"https://fnet.bmfbovespa.com.br/fnet/publico/exibirDocumento?id={Uri.EscapeDataString(GetFnetDocumentId(uri))}&cvm=true");
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0 Safari/537.36");
            }

            var response = await SendForHeadersAsync(client, request, cancellationToken);
            if ((int)response.StatusCode == 520 && attempt < 2)
            {
                response.Dispose();
                logger.LogDebug("Download retornou HTTP 520; documento={DocumentId}; host={Host}; retentativa={RetryAttempt}/2", documentId, uri?.Host, attempt + 1);
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken);
                continue;
            }

            if (response.IsSuccessStatusCode) return response;
            var statusCode = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"Falha no download; documento={documentId}; host={uri?.Host}; HTTP {(int)statusCode}; requisições={attempt + 1}.", null, statusCode);
        }
    }

    private static Task<bool> HasActivePositionAsync(PrumoDbContext dbContext, Guid assetId, CancellationToken cancellationToken) =>
        dbContext.PortfolioPositions.AnyAsync(position => position.AssetId == assetId && position.Quantity > 0, cancellationToken);

    private static Uri? GetCvmConsultationUrl(Uri? uri)
    {
        const string consultationPath = "/ENETCONSULTA/frmDownloadDocumento.aspx";
        if (!OfficialCvmHtmlExtractor.IsOfficialCvmUrl(uri)
            || !uri!.AbsolutePath.EndsWith("/frmDownloadDocumento.aspx", StringComparison.OrdinalIgnoreCase)) return null;
        var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (!parameters.Contains("descTipo=IPE", StringComparer.OrdinalIgnoreCase)) return null;
        if (uri.AbsolutePath.Equals(consultationPath, StringComparison.OrdinalIgnoreCase)
            && parameters.Contains("Tela=99", StringComparer.OrdinalIgnoreCase)) return null;
        var consultation = new UriBuilder(uri)
        {
            Path = consultationPath,
            Query = "Tela=99&" + string.Join('&', parameters.Where(parameter => !parameter.StartsWith("Tela=", StringComparison.OrdinalIgnoreCase)))
        }.Uri;
        return consultation;
    }

    private static string GetFnetDocumentId(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(parameter => parameter.Split('=', 2))
            .Where(parameter => parameter.Length == 2 && string.Equals(parameter[0], "id", StringComparison.OrdinalIgnoreCase))
            .Select(parameter => Uri.UnescapeDataString(parameter[1]))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

}

public sealed class JobProcessingOptions
{
    public TimeSpan DownloadHeadersTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(30);
    public int MaxAttempts { get; set; } = 3;
}
