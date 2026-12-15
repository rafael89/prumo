using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Prumo.Application.Abstractions;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Infrastructure.Jobs;

public sealed class PostgresProcessingJobQueue : IProcessingJobQueue
{
    private readonly PrumoDbContext dbContext;
    private readonly ILogger<PostgresProcessingJobQueue> logger;

    public PostgresProcessingJobQueue(PrumoDbContext dbContext, ILogger<PostgresProcessingJobQueue> logger)
    {
        this.dbContext = dbContext;
        this.logger = logger;
    }

    public async Task EnqueueAsync(ProcessingJob job, CancellationToken cancellationToken = default)
    {
        dbContext.ProcessingJobs.Add(job);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<ProcessingJob?> ReserveNextAsync(DateTimeOffset now, TimeSpan lease, int maxAttempts, ProcessingJobType jobType, CancellationToken cancellationToken = default)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var staleAt = now.Subtract(lease);
        var queued = (int)ProcessingJobStatus.Queued;
        var processing = (int)ProcessingJobStatus.Processing;
        var type = (int)jobType;

        var job = await dbContext.ProcessingJobs
            .FromSql($"""
                SELECT *
                FROM "ProcessingJobs"
                     WHERE "JobType" = {type}
                        AND (("Status" = {queued} AND "AvailableAt" <= {now})
                         OR ("Status" = {processing} AND "StartedAt" <= {staleAt}))
                ORDER BY "AvailableAt"
                FOR UPDATE SKIP LOCKED
                LIMIT 1
                """)
            .SingleOrDefaultAsync(cancellationToken);

        if (job is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        await dbContext.Entry(job).Reference(item => item.Document).LoadAsync(cancellationToken);
        if (job.Attempts >= maxAttempts)
        {
            job.MarkFailedPermanently(now, "Limite de tentativas excedido após expiração do lease.");
            job.Document?.MarkError();
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            logger.LogError("Tentativas esgotadas após expiração do lease do job {JobId}; documento={DocumentId}; tentativa={Attempt}", job.Id, job.DocumentId, job.Attempts);
            return null;
        }

        job.Start(now);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return job;
    }
}
