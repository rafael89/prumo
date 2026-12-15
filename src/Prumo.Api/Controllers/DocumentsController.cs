using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prumo.Domain.Enums;
using Prumo.Domain.Entities;
using Prumo.Application.Documents;
using Prumo.Application.Radar;
using Prumo.Application.Intelligence;
using Prumo.Application.Portfolio;
using Prumo.Infrastructure.Persistence;
using Prumo.Api.Models;
using Prumo.Api.Services;

namespace Prumo.Api.Controllers;

[ApiController]
[Route("api")]
public sealed class DocumentsController : ControllerBase
{
    private readonly PrumoDbContext dbContext;
    private readonly PortfolioAssessmentCurrentService currentAssessmentService;
    private readonly bool analysisEnabled;

    public DocumentsController(PrumoDbContext dbContext, PortfolioAssessmentCurrentService? currentAssessmentService = null,
        IConfiguration? configuration = null)
    {
        this.dbContext = dbContext;
        analysisEnabled = !string.Equals(configuration?["AI:Provider"]?.Trim() ?? "None", "None", StringComparison.OrdinalIgnoreCase);
        this.currentAssessmentService = currentAssessmentService ?? new PortfolioAssessmentCurrentService(
            dbContext, new PortfolioImpactAssessmentService(), new PortfolioAssessmentFreshnessEvaluator(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PortfolioAssessmentCurrentService>.Instance);
    }

    private IQueryable<Document> PortfolioDocuments(Guid portfolioId, bool activeOnly = false) =>
        dbContext.Documents.Where(document => dbContext.PortfolioPositions.Any(position =>
            position.PortfolioId == portfolioId && position.AssetId == document.AssetId && (!activeOnly || position.Quantity > 0)));

    private static IQueryable<Document> PublishedIn(IQueryable<Document> documents, int? year)
    {
        if (year is null) return documents;
        // CVM dates (including date-only publications) are stored with their original calendar date in UTC.
        var start = new DateTimeOffset(year.Value, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddYears(1);
        return documents.Where(document => document.PublishedAt >= start && document.PublishedAt < end);
    }

    [HttpGet("portfolios/{portfolioId:guid}/documents/years")]
    public async Task<ActionResult<IReadOnlyList<DocumentYearResponse>>> GetDocumentYears(Guid portfolioId, CancellationToken cancellationToken)
    {
        if (!await dbContext.Portfolios.AnyAsync(portfolio => portfolio.Id == portfolioId, cancellationToken)) return NotFound();
        var years = await PortfolioDocuments(portfolioId)
            .GroupBy(document => document.PublishedAt.UtcDateTime.Year)
            .OrderByDescending(group => group.Key)
            .Select(group => new DocumentYearResponse(group.Key, group.Count()))
            .ToListAsync(cancellationToken);
        return Ok(years);
    }

    [HttpGet("portfolios/{portfolioId:guid}/documents")]
    public async Task<ActionResult<PaginatedResponse<DocumentResponse>>> GetPortfolioDocuments(Guid portfolioId, [FromQuery] int page = 1, [FromQuery] int pageSize = 10, [FromQuery] string? asset = null, [FromQuery] DocumentProcessingStatus? status = null, [FromQuery] DocumentType? type = null, CancellationToken cancellationToken = default, [FromQuery] int? year = null)
    {
        if (year is < 1 or > 9998) return BadRequest("Ano de publicação inválido.");
        var portfolioExists = await dbContext.Portfolios.AnyAsync(portfolio => portfolio.Id == portfolioId, cancellationToken);
        if (!portfolioExists)
        {
            return NotFound();
        }

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 10, 100);
        IQueryable<Document> query = PublishedIn(PortfolioDocuments(portfolioId), year)
            .AsNoTracking()
            .Include(document => document.Asset);
        if (!string.IsNullOrWhiteSpace(asset))
        {
            var assetTerm = asset.Trim();
            query = query.Where(document => EF.Functions.ILike(document.Asset!.Ticker, $"%{assetTerm}%") || EF.Functions.ILike(document.Asset.Name, $"%{assetTerm}%"));
        }
        if (status.HasValue) query = query.Where(document => document.ProcessingStatus == status.Value);
        if (type.HasValue) query = ApplyTypeFilter(query, type.Value);
        var totalItems = await query.CountAsync(cancellationToken);
        var pagedDocuments = await query
            .OrderByDescending(document => document.PublishedAt)
            .ThenByDescending(document => document.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        var documents = pagedDocuments.Select(CreateResponse).ToList();
        documents = await AttachJobDetailsAsync(documents, cancellationToken);

        return Ok(new PaginatedResponse<DocumentResponse>(documents, page, pageSize, totalItems, (int)Math.Ceiling(totalItems / (double)pageSize)));
    }

    [HttpGet("documents/{documentId:guid}")]
    public async Task<ActionResult<DocumentResponse>> GetDocument(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await dbContext.Documents
            .AsNoTracking()
            .Include(item => item.Asset)
            .SingleOrDefaultAsync(item => item.Id == documentId, cancellationToken);

        if (document is null) return NotFound();
        var response = (await AttachJobDetailsAsync(new[] { CreateResponse(document) }, cancellationToken)).Single();
        return Ok(response);
    }

    private static IQueryable<Domain.Entities.Document> ApplyTypeFilter(IQueryable<Domain.Entities.Document> query, DocumentType type)
    {
        if (type == DocumentType.Other)
        {
            return query.Where(document => document.DocumentType == DocumentType.Other
                && !EF.Functions.ILike(document.SourceCategory ?? "", "%FATO RELEVANTE%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%FATO RELEV%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%COMUNICADO%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%RELAT%GERENCIAL%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%RELATORIO DE GESTAO%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%INFORME MENSAL%")
                && !EF.Functions.ILike(document.SourceType ?? "", "%INFORME TRIMESTRAL%"));
        }

        if (type == DocumentType.RelevantFact)
        {
            return query.Where(document => document.DocumentType == type
                || (document.DocumentType == DocumentType.Other
                    && (EF.Functions.ILike(document.SourceCategory ?? "", "%FATO RELEVANTE%")
                        || EF.Functions.ILike(document.SourceType ?? "", "%FATO RELEV%"))));
        }

        if (type == DocumentType.Communication)
        {
            return query.Where(document => document.DocumentType == type
                || (document.DocumentType == DocumentType.Other && EF.Functions.ILike(document.SourceType ?? "", "%COMUNICADO%")));
        }

        if (type == DocumentType.ManagementReport)
        {
            return query.Where(document => document.DocumentType == type
                || (document.DocumentType == DocumentType.Other && EF.Functions.ILike(document.SourceType ?? "", "%RELAT%GERENCIAL%")));
        }

        if (type == DocumentType.MonthlyReport)
        {
            return query.Where(document => document.DocumentType == type
                || (document.DocumentType == DocumentType.Other && EF.Functions.ILike(document.SourceType ?? "", "%INFORME MENSAL%")));
        }

        if (type == DocumentType.QuarterlyReport)
        {
            return query.Where(document => document.DocumentType == type
                || (document.DocumentType == DocumentType.Other && EF.Functions.ILike(document.SourceType ?? "", "%INFORME TRIMESTRAL%")));
        }

        return query.Where(document => document.DocumentType == type);
    }

    [HttpPost("portfolios/{portfolioId:guid}/documents/reprocess-failed")]
    public async Task<ActionResult<ReprocessFailedDocumentsResponse>> ReprocessFailedDocuments(Guid portfolioId, [FromBody] ReprocessFailedDocumentsRequest? request, CancellationToken cancellationToken)
    {
        if (request?.Year is < 1 or > 9998) return BadRequest("Ano de publicação inválido.");
        if (!await dbContext.Portfolios.AnyAsync(portfolio => portfolio.Id == portfolioId, cancellationToken)) return NotFound();
        var errorFilter = request?.ErrorContains?.Trim();
        var eligibleDocuments = PublishedIn(PortfolioDocuments(portfolioId, activeOnly: true), request?.Year);
        var jobs = await dbContext.ProcessingJobs
            .Include(job => job.Document)
            .Where(job => (job.JobType == ProcessingJobType.AnalyzeDocument || job.JobType == ProcessingJobType.DownloadDocument)
                && job.Status == ProcessingJobStatus.Failed
                && job.Document!.ProcessingStatus == DocumentProcessingStatus.Error
                && !dbContext.ProcessingJobs.Any(active => active.DocumentId == job.DocumentId && active.JobType == job.JobType
                    && (active.Status == ProcessingJobStatus.Queued || active.Status == ProcessingJobStatus.Processing))
                && eligibleDocuments.Any(document => document.Id == job.DocumentId)
                && (string.IsNullOrEmpty(errorFilter) || (job.LastError != null && EF.Functions.ILike(job.LastError, $"%{errorFilter}%"))))
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var downloadsQueued = jobs.Where(job => job.JobType == ProcessingJobType.DownloadDocument)
            .Select(job => job.DocumentId).ToHashSet();
        foreach (var job in jobs.GroupBy(job => (job.DocumentId, job.JobType)).Select(group => group.OrderByDescending(job => job.CompletedAt).First()))
        {
            job.Requeue(now);
            if (job.Document is null) continue;

            if (job.JobType == ProcessingJobType.DownloadDocument)
            {
                job.Document.MarkPendingDownload();
            }
            else if (string.IsNullOrWhiteSpace(job.Document.FilePath))
            {
                job.Document.MarkPendingDownload();
                var activeDownload = await dbContext.ProcessingJobs.AnyAsync(item => item.DocumentId == job.DocumentId
                    && item.JobType == ProcessingJobType.DownloadDocument
                    && (item.Status == ProcessingJobStatus.Queued || item.Status == ProcessingJobStatus.Processing), cancellationToken);
                if (!activeDownload && downloadsQueued.Add(job.DocumentId)) dbContext.ProcessingJobs.Add(new ProcessingJob(job.DocumentId, ProcessingJobType.DownloadDocument, now));
            }
            else job.Document.MarkWaitingProcessing();
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return Ok(new ReprocessFailedDocumentsResponse(jobs.Select(job => (job.DocumentId, job.JobType)).Distinct().Count()));
    }

    [HttpGet("portfolios/{portfolioId:guid}/document-processing-status")]
    public async Task<ActionResult<ProcessingStatusResponse>> GetDocumentProcessingStatus(Guid portfolioId, CancellationToken cancellationToken, [FromQuery] int? year = null)
    {
        if (year is < 1 or > 9998) return BadRequest("Ano de publicação inválido.");
        if (!await dbContext.Portfolios.AnyAsync(portfolio => portfolio.Id == portfolioId, cancellationToken)) return NotFound();

        var counts = await PublishedIn(PortfolioDocuments(portfolioId, activeOnly: true), year)
            .Select(document => new
            {
                document.ProcessingStatus,
                NextJobAt = dbContext.ProcessingJobs.Where(job => job.DocumentId == document.Id
                    && (analysisEnabled || job.JobType == ProcessingJobType.DownloadDocument)
                    && (job.Status == ProcessingJobStatus.Queued || job.Status == ProcessingJobStatus.Processing))
                    .Min(job => (DateTimeOffset?)job.AvailableAt)
            })
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Processing = group.Count(item => item.NextJobAt != null && item.ProcessingStatus == DocumentProcessingStatus.Processing),
                Pending = group.Count(item => item.NextJobAt != null && (item.ProcessingStatus == DocumentProcessingStatus.Discovered
                    || item.ProcessingStatus == DocumentProcessingStatus.Downloaded || item.ProcessingStatus == DocumentProcessingStatus.WaitingProcessing
                    || item.ProcessingStatus == DocumentProcessingStatus.Error)),
                Failed = group.Count(item => item.NextJobAt == null && item.ProcessingStatus == DocumentProcessingStatus.Error),
                NextJobAt = group.Min(item => item.NextJobAt)
            })
            .SingleOrDefaultAsync(cancellationToken);
        var processing = counts?.Processing ?? 0;
        var pending = counts?.Pending ?? 0;
        var failed = counts?.Failed ?? 0;
        var state = processing > 0 ? "Processing" : pending > 0 ? "Pending" : failed > 0 ? "Failed" : "Completed";
        var message = state switch
        {
            "Processing" => "Estamos processando seus documentos.",
            "Pending" => "Há documentos aguardando processamento.",
            "Failed" => "Não foi possível processar um ou mais documentos.",
            _ => "Nenhum processamento pendente."
        };
        return Ok(new ProcessingStatusResponse(state, pending + processing, failed, message, counts?.NextJobAt));
    }

    [HttpGet("documents/{documentId:guid}/analysis")]
    public async Task<ActionResult<DocumentAnalysisResponse>> GetLatestAnalysis(Guid documentId, [FromQuery] Guid? portfolioId, CancellationToken cancellationToken)
    {
        var document = await dbContext.Documents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == documentId, cancellationToken);
        if (document is null)
        {
            return NotFound();
        }

        var analysisDocumentId = document.DuplicateOfDocumentId ?? document.Id;
        var analysis = await dbContext.DocumentAnalyses
            .AsNoTracking()
            .Include(item => item.Document!).ThenInclude(item => item!.Asset)
            .Where(item => item.DocumentId == analysisDocumentId && item.Document!.AssetId == document.AssetId)
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (analysis is null) return NotFound();
        var assessment = portfolioId.HasValue
            ? await CreateAssessment(analysis, portfolioId.Value, cancellationToken)
            : null;
        return Ok(CreateAnalysisResponse(analysis, assessment));
    }

    [NonAction]
    public Task<ActionResult<DocumentAnalysisResponse>> GetLatestAnalysis(Guid documentId, CancellationToken cancellationToken)
        => GetLatestAnalysis(documentId, null, cancellationToken);

    private async Task<PortfolioDocumentAssessment?> CreateAssessment(Domain.Entities.DocumentAnalysis analysis, Guid portfolioId, CancellationToken cancellationToken)
    {
        var position = await dbContext.PortfolioPositions.Include(p => p.Asset)
            .SingleOrDefaultAsync(p => p.PortfolioId == portfolioId && p.AssetId == analysis.Document!.AssetId && p.Quantity > 0, cancellationToken);
        if (position is null) return null;
        var portfolio = await dbContext.Portfolios.AsNoTracking()
            .Include(item => item.Positions).ThenInclude(item => item.Asset)
            .SingleOrDefaultAsync(item => item.Id == portfolioId, cancellationToken);
        if (portfolio is null) return null;
        var targets = await dbContext.TargetAllocations.AsNoTracking()
            .Where(item => item.PortfolioId == portfolioId)
            .ToListAsync(cancellationToken);
        var loadedAssessments = await dbContext.PortfolioAssessments.AsNoTracking().AsSplitQuery()
            .Include(item => item.InvestmentEvent!).ThenInclude(item => item.AffectedAssets)
            .Include(item => item.InvestmentEvent!).ThenInclude(item => item.Evidence)
            .Include(item => item.InvestmentEvent!).ThenInclude(item => item.DocumentAnalysis!).ThenInclude(item => item.Document)
            .Where(item => item.PortfolioId == portfolioId && item.InvestmentEvent!.DocumentAnalysisId == analysis.Id)
            .ToListAsync(cancellationToken);
        if (loadedAssessments.Count == 0) return null;
        var current = await currentAssessmentService.EnsureFreshAsync(portfolio, targets, loadedAssessments, cancellationToken);
        var assessments = current.Concat(loadedAssessments.Where(item => item.Status == AssessmentStatus.Closed
            && item.InvestmentEvent is not null && RadarEligibilityPolicy.IsEligible(item.InvestmentEvent))).ToList();
        if (assessments.Count == 0) return null;
        var persisted = RadarAssessmentSelector.SelectRepresentative(assessments);

        var radarStatus = persisted.Status == AssessmentStatus.Closed
            ? RadarItemStatus.Resolved
            : RadarItemStatus.Unread;
        return new PortfolioDocumentAssessment(
            portfolioId,
            persisted.InvestmentEvent!.AffectedAssets.FirstOrDefault()?.Id ?? position.AssetId,
            analysis.Id,
            position.CurrentValue,
            position.PortfolioWeight,
            RadarAttentionNowPolicy.RequiresAttention(persisted),
            persisted.WhyItMatters,
            (RadarPriority)persisted.AttentionPriority,
            Array.Empty<RadarReason>(),
            radarStatus,
            persisted.ActionRequirement,
            persisted.CapitalDecisionImpact);
    }

    private static DocumentResponse CreateResponse(Domain.Entities.Document document)
    {
        return new DocumentResponse(
            document.Id,
            document.Asset?.Ticker ?? string.Empty,
            document.Asset?.Name ?? string.Empty,
            document.DocumentType,
            document.CanonicalDocumentType,
            document.SourceCategory,
            document.SourceType,
            document.SourceSpecies,
            document.PublishedAt,
            document.SourceName,
            document.SourceUrl,
            document.FilePath,
            document.ProcessingStatus,
            document.IgnoredReason,
            document.DiscoveredAt,
            document.ProcessedAt,
            DuplicateOfDocumentId: document.DuplicateOfDocumentId);
    }

    private async Task<List<DocumentResponse>> AttachJobDetailsAsync(IEnumerable<DocumentResponse> documents, CancellationToken cancellationToken)
    {
        var responses = documents.ToList();
        var documentIds = responses.Select(document => document.Id).ToArray();
        var jobs = await dbContext.ProcessingJobs.AsNoTracking()
            .Where(job => documentIds.Contains(job.DocumentId))
            .OrderByDescending(job => job.StartedAt ?? job.CompletedAt ?? job.AvailableAt)
            .ToListAsync(cancellationToken);
        return responses.Select(document =>
        {
            if (document.ProcessingStatus == DocumentProcessingStatus.Processed)
            {
                return document with { JobStatus = ProcessingJobStatus.Completed.ToString(), RetryAt = null, LastError = null };
            }

            var documentJobs = jobs.Where(item => item.DocumentId == document.Id).ToList();
            var job = documentJobs.FirstOrDefault(item => item.Status == ProcessingJobStatus.Processing)
                ?? documentJobs.FirstOrDefault(item => item.Status == ProcessingJobStatus.Queued && item.LastError != null)
                ?? documentJobs.FirstOrDefault(item => item.Status == ProcessingJobStatus.Queued)
                ?? documentJobs.FirstOrDefault();
            return job is null ? document : document with { JobStatus = job.Status.ToString(), Attempts = job.Attempts, RetryAt = job.Status == ProcessingJobStatus.Queued ? job.AvailableAt : null, LastError = job.LastError };
        }).ToList();
    }

    private static DocumentAnalysisResponse CreateAnalysisResponse(Domain.Entities.DocumentAnalysis analysis, PortfolioDocumentAssessment? assessment = null)
    {
        return new DocumentAnalysisResponse(
            analysis.Id,
            analysis.DocumentId,
            analysis.Model,
            analysis.PromptVersion,
            analysis.Importance.ToString(),
            analysis.Classification.ToString(),
            analysis.RequiresAction,
            analysis.SuggestedAction.ToString(),
            analysis.Summary,
            analysis.Impact,
            assessment?.PortfolioImpactText ?? "O impacto na carteira é calculado separadamente para cada carteira.",
            analysis.AffectedAssets,
            analysis.Confidence,
            analysis.CreatedAt,
            analysis.Document!.PublishedAt,
            assessment is null ? null : new PortfolioAssessmentResponse(assessment.PortfolioId, assessment.AssetId, assessment.CurrentValue, assessment.CurrentWeight, assessment.Priority.ToString(), assessment.RequiresAttention, assessment.Reasons.Select(r => r.ToString()).ToList(), assessment.PortfolioImpactText, assessment.ActionRequirement.ToString(), assessment.CapitalDecisionImpact.ToString()));
    }
}

public sealed record DocumentResponse(
    Guid Id,
    string Ticker,
    string AssetName,
    DocumentType DocumentType,
    DocumentType CanonicalDocumentType,
    string? SourceCategory,
    string? SourceType,
    string? SourceSpecies,
    DateTimeOffset PublishedAt,
    string SourceName,
    string SourceUrl,
    string? FilePath,
    DocumentProcessingStatus ProcessingStatus,
    string? IgnoredReason,
    DateTimeOffset DiscoveredAt,
    DateTimeOffset? ProcessedAt,
    string? JobStatus = null,
    int Attempts = 0,
    DateTimeOffset? RetryAt = null,
    string? LastError = null,
    Guid? DuplicateOfDocumentId = null)
{
    public bool IsDistributionNotice => FiiDistributionNoticeParser.IsNotice(SourceCategory, SourceType);
}

public sealed record DocumentYearResponse(int Year, int Count);
public sealed record ReprocessFailedDocumentsRequest(string? ErrorContains = null, int? Year = null);
public sealed record ReprocessFailedDocumentsResponse(int RequeuedCount);

public sealed record ProcessingStatusResponse(string Status, int ActiveCount, int FailedCount, string Message, DateTimeOffset? NextJobAt);

public sealed record DocumentAnalysisResponse(
    Guid Id,
    Guid DocumentId,
    string Model,
    string PromptVersion,
    string Importance,
    string Classification,
    bool RequiresAction,
    string SuggestedAction,
    string Summary,
    string Impact,
    string PortfolioImpact,
    IReadOnlyList<string> AffectedAssets,
    decimal Confidence,
    DateTimeOffset CreatedAt,
    DateTimeOffset PublishedAt,
    PortfolioAssessmentResponse? PortfolioAssessment = null);

public sealed record PortfolioAssessmentResponse(Guid PortfolioId, Guid AssetId, decimal? CurrentValue, decimal CurrentWeight, string Priority, bool RequiresAttention, IReadOnlyList<string> Reasons, string PortfolioImpactText, string ActionRequirement = "None", string CapitalDecisionImpact = "None");
