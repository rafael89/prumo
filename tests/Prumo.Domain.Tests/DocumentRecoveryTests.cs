using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Prumo.Api.Controllers;
using Prumo.Application.Abstractions;
using Prumo.Application.PortfolioImports;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Documents;
using Prumo.Infrastructure.Jobs;
using Prumo.Infrastructure.Logging;
using Prumo.Infrastructure.Notifications;
using Prumo.Infrastructure.Persistence;
using Prumo.Worker;

namespace Prumo.Domain.Tests;

public sealed class DocumentRecoveryTests
{
    [Fact]
    public void Extended_schedule_covers_gateway_status_codes_and_is_bounded()
    {
        foreach (var status in new[] { 502, 503, 504, 520 })
            Assert.True(DocumentDownloadRetryPolicy.IsTemporaryOutage((HttpStatusCode)status));
        Assert.False(DocumentDownloadRetryPolicy.IsTemporaryOutage(HttpStatusCode.NotFound));
        Assert.False(DocumentDownloadRetryPolicy.IsTemporaryOutage(null));
        Assert.Equal(7, DocumentDownloadRetryPolicy.MaxAttempts);
        Assert.Equal(new double[] { 1, 5, 15, 30, 60, 360 },
            Enumerable.Range(1, 6).Select(i => DocumentDownloadRetryPolicy.DelayAfter(i).TotalMinutes));
    }

    [Fact]
    public async Task Analysis_preserves_the_download_and_only_alerts_when_retries_run_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var notifications = new Notifications();
        using var services = new ServiceCollection().AddLogging(logging => logging.AddProvider(CreateProvider(notifications)))
            .BuildServiceProvider();
        using var metrics = new WorkerMetrics();
        using var worker = new DocumentAnalysisWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobProcessingOptions()), services.GetRequiredService<ILogger<DocumentAnalysisWorker>>(), metrics);
        await using var db = new PrumoDbContext(new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var document = new Document(Guid.NewGuid(), DocumentType.Communication, DateTimeOffset.UtcNow, "CVM", null,
            "https://example.test/doc", "fingerprint");
        document.MarkDownloaded("teste.pdf", "hash");
        var job = new ProcessingJob(document.Id, ProcessingJobType.AnalyzeDocument, DateTimeOffset.UtcNow);
        db.AddRange(document, job);
        var error = new HttpRequestException("HTTP 503", null, HttpStatusCode.ServiceUnavailable);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            job.Start(job.AvailableAt);
            await db.SaveChangesAsync(ct);
            await worker.FailJobAsync(db, job.Id, error.Message, error, ct);
            job = await db.ProcessingJobs.Include(j => j.Document).SingleAsync(ct);
            Assert.Equal("teste.pdf", job.Document!.FilePath);
            if (attempt < 3)
            {
                Assert.Equal(DocumentProcessingStatus.WaitingProcessing, job.Document.ProcessingStatus);
                Assert.Equal(ProcessingJobStatus.Queued, job.Status);
                Assert.Empty(notifications.Messages);
            }
        }
        Assert.Equal(DocumentProcessingStatus.Error, job.Document!.ProcessingStatus);
        Assert.Equal(ProcessingJobStatus.Failed, job.Status);
        Assert.Equal(LogLevel.Error, Assert.Single(notifications.Messages).Level);
    }

    [Fact]
    public void Discord_skips_recovery_but_still_reports_unrelated_warnings_and_errors()
    {
        var notifications = new Notifications();
        using var provider = CreateProvider(notifications);
        var logger = provider.CreateLogger("Worker");
        logger.LogWarning(DocumentLogEvents.AutomaticRecovery, "retry");
        logger.LogWarning("outro aviso");
        logger.LogError("falha final");
        Assert.Equal(new[] { "outro aviso", "falha final" }, notifications.Messages.Select(n => n.Message));
    }

    [RelationalFact]
    public Task Resumes_recent_gateway_failure_and_bounds_retries_across_worker_scopes() =>
        VerifyDownloadRecoveryAsync(timeout: false);

    [RelationalFact]
    public Task Resumes_recent_timeout_and_bounds_retries_across_worker_scopes() =>
        VerifyDownloadRecoveryAsync(timeout: true);

    private static async Task VerifyDownloadRecoveryAsync(bool timeout)
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_download_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection))
            await create.ExecuteNonQueryAsync(ct);
        try
        {
            admin.Database = database;
            var notifications = new Notifications();
            using var http = new TestDownload(timeout);
            await using var services = new ServiceCollection()
                .AddDbContext<PrumoDbContext>(o => o.UseNpgsql(admin.ConnectionString))
                .AddScoped<IProcessingJobQueue, PostgresProcessingJobQueue>()
                .AddSingleton<IFileStorage>(new Storage())
                .AddLogging(logging => logging.AddProvider(CreateProvider(notifications)))
                .BuildServiceProvider();
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PrumoDbContext>();
            await db.Database.MigrateAsync("20261205120000_IgnoreMeetTheManagersInvitations", ct);
            var asset = new Asset("TEST11", "Teste", AssetType.Fii, null);
            var portfolio = new Portfolio("Carteira");
            portfolio.Positions.Add(new(portfolio.Id, asset.Id, 1, 100, 100));
            db.AddRange(asset, portfolio);
            var now = DateTimeOffset.UtcNow;
            ProcessingJob Seed(string error, DateTimeOffset failedAt)
            {
                const string url = "https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id=1";
                var document = new Document(asset.Id, DocumentType.Communication, now, "CVM/FNET", null,
                    url, Guid.NewGuid().ToString(), url);
                var job = new ProcessingJob(document.Id, ProcessingJobType.DownloadDocument, failedAt);
                for (var i = 0; i < 3; i++)
                {
                    job.Start(failedAt);
                    job.Fail(failedAt, error, 3, TimeSpan.Zero);
                }
                document.MarkError();
                db.AddRange(document, job);
                return job;
            }
            var error = timeout ? "O download do documento excedeu o tempo limite."
                : "Falha no download; host=fnet.bmfbovespa.com.br; HTTP 502; requisições=1.";
            var target = Seed(error, now.AddHours(-1));
            Seed("Falha no download; host=fnet.bmfbovespa.com.br; HTTP 404; requisições=1.", now);
            Seed(error, now.AddDays(-8));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            await db.Database.MigrateAsync(ct);
            var resumed = await db.ProcessingJobs.AsNoTracking().SingleAsync(j => j.Status == ProcessingJobStatus.Queued, ct);
            Assert.Equal(target.Id, resumed.Id);
            Assert.Equal(3, resumed.Attempts);

            var controller = new DocumentsController(db);
            using var metrics = new WorkerMetrics();
            using var worker = new DocumentDownloadWorker(services.GetRequiredService<IServiceScopeFactory>(), http,
                Options.Create(new JobProcessingOptions { PollInterval = TimeSpan.Zero }),
                services.GetRequiredService<ILogger<DocumentDownloadWorker>>(), metrics, Options.Create(new DocumentRetentionOptions()));
            async Task<DocumentResponse> ReadDocument() => Assert.IsType<DocumentResponse>(Assert.IsType<OkObjectResult>(
                (await controller.GetDocument(target.DocumentId, ct)).Result).Value);
            async Task<ProcessingStatusResponse> ReadStatus() => Assert.IsType<ProcessingStatusResponse>(Assert.IsType<OkObjectResult>(
                (await controller.GetDocumentProcessingStatus(portfolio.Id, ct)).Result).Value);

            Assert.Equal(DocumentProcessingStatus.Discovered, (await ReadDocument()).ProcessingStatus);
            foreach (var minutes in new[] { 30, 60, 360 })
            {
                var before = DateTimeOffset.UtcNow.AddMinutes(minutes).AddSeconds(-1);
                await worker.ProcessNextAsync(ct);
                var pending = await ReadDocument();
                Assert.Equal("Queued", pending.JobStatus);
                Assert.InRange(pending.RetryAt!.Value, before, DateTimeOffset.UtcNow.AddMinutes(minutes));
                Assert.Equal(DocumentProcessingStatus.Discovered, pending.ProcessingStatus);
                var status = await ReadStatus();
                Assert.Equal(1, status.ActiveCount);
                Assert.Equal(2, status.FailedCount);
                Assert.Equal(pending.RetryAt, status.NextJobAt);
                Assert.Empty(notifications.Messages);
                await db.ProcessingJobs.Where(j => j.Id == target.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(j => j.AvailableAt, now), ct);
            }
            await worker.ProcessNextAsync(ct);
            var failed = await ReadDocument();
            Assert.Equal(7, failed.Attempts);
            Assert.Equal(DocumentProcessingStatus.Error, failed.ProcessingStatus);
            Assert.Null(failed.RetryAt);
            Assert.Contains(timeout ? "etapa=cabeçalhos" : "HTTP 502", failed.LastError);
            Assert.Equal(3, (await ReadStatus()).FailedCount);
            Assert.Equal(LogLevel.Error, Assert.Single(notifications.Messages).Level);

            http.Available = true;
            await controller.ReprocessFailedDocuments(portfolio.Id, new(target.DocumentId.ToString()), ct);
            await worker.ProcessNextAsync(ct);
            var recovered = await ReadDocument();
            Assert.Equal(DocumentProcessingStatus.WaitingProcessing, recovered.ProcessingStatus);
            Assert.Null(recovered.LastError);
            Assert.Equal(1, await db.ProcessingJobs.CountAsync(j => j.DocumentId == target.DocumentId && j.JobType == ProcessingJobType.AnalyzeDocument, ct));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static DiscordLogLoggerProvider CreateProvider(Notifications notifications) =>
        new(notifications, Options.Create(new DiscordOptions { Enabled = true, WebhookUrl = "https://example.test" }), "Worker");

    private sealed class Notifications : IDiscordLogNotifier
    {
        public List<DiscordLogNotification> Messages { get; } = [];
        public void Enqueue(DiscordLogNotification notification) => Messages.Add(notification);
    }

    private sealed class TestDownload(bool timeout) : HttpMessageHandler, IHttpClientFactory
    {
        public bool Available { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Available && timeout) throw new TimeoutException();
            return Task.FromResult(Available ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-1.7"u8.ToArray()) }
                : new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }

    private sealed class Storage : IFileStorage
    {
        public Task<StoredFile> SaveAsync(Guid documentId, Stream content, string extension, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StoredFile("teste.pdf", "hash"));
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
