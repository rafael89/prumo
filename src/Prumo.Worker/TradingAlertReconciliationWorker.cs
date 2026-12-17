using System.Security.Cryptography;
using Prumo.Application.Abstractions;
using Prumo.Domain.Entities;
using Prumo.Infrastructure.Documents;

namespace Prumo.Worker;

public sealed class TradingAlertReconciliationWorker(
    IServiceScopeFactory scopes, IFileStorage storage, IPdfTextExtractor extractor,
    DocumentDownloadWorker downloads, IHttpClientFactory clients,
    ILogger<TradingAlertReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<HistoricalMaterialityReconciliationService>();
            await service.ReconcileTradingAlertsAsync(ReadSourceAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Falha ao recuperar avisos de negociação para o Radar."); }
    }

    private async Task<string?> ReadSourceAsync(Document document, CancellationToken ct)
    {
        try
        {
            if (document.FilePath is { } path && await storage.ExistsAsync(path, ct))
            {
                await using var file = await storage.OpenReadAsync(path, ct);
                return (await extractor.ExtractAsync(file, ct)).Text;
            }
            // Retention may have removed the PDF. Only accept the original FNet file.
            if (document.FileHash is null || !Uri.TryCreate(document.DownloadUrl, UriKind.Absolute, out var uri)
                || !OfficialCvmHtmlExtractor.IsOfficialFnetUrl(uri)) return null;
            using var client = clients.CreateClient("documents");
            var (payload, kind) = await downloads.DownloadPayloadAsync(client, document.Id, uri.AbsoluteUri, ct);
            if (kind != DocumentPayloadKind.Pdf || Convert.ToHexStringLower(SHA256.HashData(payload)) != document.FileHash)
                return null;
            await using var pdf = new MemoryStream(payload, writable: false);
            return (await extractor.ExtractAsync(pdf, ct)).Text;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or InvalidDataException)
        {
            logger.LogWarning(ex, "Não foi possível conferir o aviso de negociação {DocumentId}.", document.Id);
            return null;
        }
    }
}
