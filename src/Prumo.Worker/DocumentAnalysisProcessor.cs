using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Prumo.Application.Abstractions;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Application.Portfolio;
using Prumo.Application.Intelligence;
using Prumo.Application.PortfolioImports;
using Prumo.Application.Documents;
using Prumo.Infrastructure.Persistence;
using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Prumo.Application.Radar;

namespace Prumo.Worker;

public sealed partial class DocumentAnalysisProcessor
{
    internal static readonly TimeSpan BatchDelay = TimeSpan.FromMinutes(3);
    private readonly PrumoDbContext dbContext;
    private readonly IFileStorage fileStorage;
    private readonly IPdfTextExtractor pdfTextExtractor;
    private readonly ITextQualityValidator textQualityValidator;
    private readonly IAiAnalysisService aiAnalysisService;
    private readonly ILogger<DocumentAnalysisProcessor> logger;
    private readonly IPortfolioImpactAssessmentService portfolioImpactAssessmentService;
    private readonly DocumentRetentionOptions retention;

    public DocumentAnalysisProcessor(
        PrumoDbContext dbContext,
        IFileStorage fileStorage,
        IPdfTextExtractor pdfTextExtractor,
        ITextQualityValidator textQualityValidator,
        IAiAnalysisService aiAnalysisService,
        IPortfolioImpactAssessmentService portfolioImpactAssessmentService,
        ILogger<DocumentAnalysisProcessor> logger,
        IOptions<DocumentRetentionOptions> retention)
    {
        this.dbContext = dbContext;
        this.fileStorage = fileStorage;
        this.pdfTextExtractor = pdfTextExtractor;
        this.textQualityValidator = textQualityValidator;
        this.aiAnalysisService = aiAnalysisService;
        this.portfolioImpactAssessmentService = portfolioImpactAssessmentService;
        this.logger = logger;
        this.retention = retention.Value;
    }

    public DocumentAnalysisProcessor(
        PrumoDbContext dbContext,
        IFileStorage fileStorage,
        IPdfTextExtractor pdfTextExtractor,
        ITextQualityValidator textQualityValidator,
        IAiAnalysisService aiAnalysisService,
        ILogger<DocumentAnalysisProcessor> logger)
        : this(dbContext, fileStorage, pdfTextExtractor, textQualityValidator, aiAnalysisService, new PortfolioImpactAssessmentService(), logger, Options.Create(new DocumentRetentionOptions()))
    {
    }

    public async Task ProcessAsync(ProcessingJob job, CancellationToken cancellationToken)
    {
        var document = job.Document ?? await dbContext.Documents
            .Include(item => item.Asset)
            .SingleOrDefaultAsync(item => item.Id == job.DocumentId, cancellationToken)
            ?? throw new InvalidOperationException("Documento do job nao encontrado.");

        var ignoredReason = DocumentClassificationPolicy.GetAutomaticAnalysisIgnoredReason(
            document.SourceCategory, document.SourceType, document.SourceSpecies, document.SourceName, document.SourceIdentifier);
        if (ignoredReason is not null)
        {
            document.MarkIgnored(ignoredReason);
            job.Complete(DateTimeOffset.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        var latestDownload = await dbContext.ProcessingJobs
            .Where(item => item.JobType == ProcessingJobType.DownloadDocument
                && item.Document!.AssetId == document.AssetId && item.Status == ProcessingJobStatus.Completed)
            .MaxAsync(item => item.CompletedAt, cancellationToken);
        if (latestDownload.HasValue && latestDownload.Value.Add(BatchDelay) > DateTimeOffset.UtcNow)
        {
            job.Defer(latestDownload.Value.Add(BatchDelay));
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        // Serialize each asset across worker instances without holding a database
        // transaction open during the AI request. Disposing this dedicated, unpooled
        // connection releases the session lock even on cancellation or failure.
        NpgsqlConnection? contentLock = null;
        try
        {
            if (dbContext.Database.IsNpgsql())
            {
                var settings = new NpgsqlConnectionStringBuilder(dbContext.Database.GetConnectionString()) { Pooling = false };
                contentLock = new NpgsqlConnection(settings.ConnectionString);
                await contentLock.OpenAsync(cancellationToken);
                await using var command = contentLock.CreateCommand();
                command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@identity, 0))";
                command.Parameters.AddWithValue("identity", $"document-content:{document.AssetId}");
                if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    job.Defer(DateTimeOffset.UtcNow.AddMinutes(1));
                    await dbContext.SaveChangesAsync(cancellationToken);
                    return;
                }
            }

            await ProcessContentAsync(job, document, cancellationToken);
        }
        finally
        {
            if (contentLock is not null) await contentLock.DisposeAsync();
        }
    }

    private async Task ProcessContentAsync(ProcessingJob job, Document document, CancellationToken cancellationToken)
    {
        if (await TryReuseAnalysisAsync(job, document, cancellationToken)) return;

        var existingAnalysis = await dbContext.DocumentAnalyses
            .Include(item => item.Document)
            .ThenInclude(item => item!.Asset)
            .FirstOrDefaultAsync(item => item.DocumentId == document.Id, cancellationToken);
        if (existingAnalysis is not null)
        {
            if (existingAnalysis.PromptVersion == DocumentAnalysisPrompt.GlobalVersion)
                await EnsureExistingAnalysisFeedsRadarAsync(existingAnalysis, cancellationToken);
            document.MarkProcessed();
            job.Complete(DateTimeOffset.UtcNow);
            await SaveChangesHandlingConcurrentAssessmentsAsync(cancellationToken);
            logger.LogInformation("Analise ja persistida para o job {JobId}; finalizando de forma idempotente.", job.Id);
            return;
        }

        if (string.IsNullOrWhiteSpace(document.FilePath))
        {
            if (await dbContext.ProcessingJobs.AnyAsync(item => item.DocumentId == document.Id
                && item.JobType == ProcessingJobType.DownloadDocument
                && (item.Status == ProcessingJobStatus.Queued || item.Status == ProcessingJobStatus.Processing), cancellationToken))
            {
                job.Defer(DateTimeOffset.UtcNow.AddMinutes(1));
                await dbContext.SaveChangesAsync(cancellationToken);
                return;
            }
            throw new InvalidOperationException("Documento sem arquivo armazenado.");
        }

        document.MarkProcessing();
        logger.LogInformation("Iniciando extracao do documento {DocumentId} para o job {JobId}.", document.Id, job.Id);

        // Only persist text for documents the forecast may also open. A queued document
        // can arrive without its Asset navigation, so avoid an extra query for its class.
        bool MayReport(AssetClass assetClass) => DocumentClassificationPolicy.MayReportDistribution(assetClass,
            document.DocumentType, document.SourceCategory, document.SourceType, document.SourceSpecies);
        var reusable = document.Asset is { } asset ? MayReport(asset.AssetClass)
            : MayReport(AssetClass.Fii) || MayReport(AssetClass.BrazilianStock);
        var extraction = await fileStorage.ExtractTextAsync(document.FilePath, reusable ? document.FileHash : null,
            pdfTextExtractor, cancellationToken);
        if (!extraction.Succeeded)
        {
            logger.LogWarning("Falha na extracao do documento {DocumentId}: {Error}", document.Id, extraction.Error);
            throw new InvalidOperationException(extraction.Error ?? "Falha ao extrair texto do PDF.");
        }

        logger.LogInformation("Extracao concluida para o documento {DocumentId}; caracteres={CharacterCount}.", document.Id, extraction.Text.Length);
        var quality = textQualityValidator.Validate(extraction.Text);
        if (!quality.IsValid)
        {
            logger.LogWarning("Texto rejeitado para o documento {DocumentId}; caracteres={CharacterCount}; printableRatio={PrintableRatio}; motivo={Error}", document.Id, quality.CharacterCount, quality.PrintableCharacterRatio, quality.Error);
            throw new InvalidOperationException(quality.Error ?? "Texto do documento invalido.");
        }

        var normalizedText = RadarEventPolicy.Normalize(extraction.Text);
        var comparisonText = normalizedText;
        if (normalizedText.Contains("ATA DA REUNIÃO", StringComparison.OrdinalIgnoreCase)
            && normalizedText.Contains("ORDEM DO DIA:", StringComparison.OrdinalIgnoreCase)
            && normalizedText.Contains("DELIBERAÇÕES TOMADAS:", StringComparison.OrdinalIgnoreCase))
        {
            // The chair of the session is separate from the resolutions recorded in the minutes.
            comparisonText = MeetingChair().Replace(normalizedText, "$1");
        }
        document.SetTextHash(HashText(comparisonText));
        var originalTextHash = comparisonText == normalizedText ? null : HashText(normalizedText);
        if (await TryReuseAnalysisAsync(job, document, cancellationToken, originalTextHash)) return;

        var context = await BuildDocumentContextAsync(document, cancellationToken);
        logger.LogInformation("Iniciando analise do documento {DocumentId}; providerModel={Model}; promptVersion={PromptVersion}.", document.Id, aiAnalysisService.Model, aiAnalysisService.PromptVersion);

        var result = await aiAnalysisService.AnalyzeAsync(extraction.Text, context, cancellationToken);
        var eventResults = (result.Events ?? Array.Empty<AiInvestmentEventResult>()).Select(e =>
        {
            var details = e.RadarDetails;
            if (details is null && result.Events?.Count == 1)
                details = new RadarEventDetails(AttentionBasis: result.AttentionBasis, AttentionReason: result.AttentionReason, AttentionEvidence: result.AttentionEvidence);
            var validated = RadarEventPolicy.Validate(details, extraction.Text, result.Importance);
            var normalization = DocumentMaterialityNormalization.Normalize(Enum.Parse<AnalysisImportance>(validated.Importance!),
                Enum.Parse<AnalysisClassification>(e.EventType.ToString()), false, SuggestedAction.NoAction, e.Summary, "",
                new[] { new MaterialityEventFacts(e.Summary, e.Facts) });
            validated = validated with { Importance = normalization.Importance.ToString() };
            return e with { RadarDetails = validated,
                Facts = e.Facts.Where(fact => RadarEventPolicy.IsLiteral(extraction.Text, fact)).ToArray() };
        }).ToArray();
        if (document.DocumentType is DocumentType.RelevantFact or DocumentType.Communication
            && result.Classification is AnalysisClassification.Operational or AnalysisClassification.Other
            && !result.RequiresAction && result.Importance != AnalysisImportance.Critical
            && eventResults is [] or [{ EventType: InvestmentEventType.Operational or InvestmentEventType.Other,
                RadarDetails.AttentionBasis: "UNKNOWN", RadarDetails.Importance: not "Critical" }]
            && TradingAlertPolicy.Detect(normalizedText, document.PublishedAt) is { } alert)
        {
            var existing = eventResults.SingleOrDefault();
            eventResults = [new(InvestmentEventType.Operational, existing?.OccurredAt,
                existing?.Summary ?? result.Summary, existing?.Facts ?? [], [context.Ticker], alert)];
            result = result with { SuggestedAction = SuggestedAction.Monitor };
        }
        var globalImportance = eventResults.Length > 0
            ? eventResults.Select(e => Enum.Parse<AnalysisImportance>(e.RadarDetails!.Importance!)).Min()
            : result.Importance == AnalysisImportance.Critical ? AnalysisImportance.Relevant : result.Importance;
        result = result with { Events = eventResults, Importance = globalImportance };
        // A claimed change must cite the actual source, not a generated explanation.
        if (result.AttentionBasis is not ("CHANGE" or "DEADLINE" or "DECISION")
            || string.IsNullOrWhiteSpace(result.AttentionReason)
            || !RadarEventPolicy.IsLiteral(extraction.Text, result.AttentionEvidence))
            result = result with { AttentionBasis = "UNKNOWN", AttentionEvidence = null, RequiresAction = false, SuggestedAction = SuggestedAction.Monitor };
        var analysis = new DocumentAnalysis(
            job.Id,
            document.Id,
            result.Model ?? aiAnalysisService.Model,
            aiAnalysisService.PromptVersion,
            result.Importance,
            result.Classification,
            result.RequiresAction,
            result.SuggestedAction,
            result.Summary,
            result.Impact,
            "O impacto na carteira é calculado separadamente para cada carteira.",
            result.AffectedAssets,
            result.Confidence,
            result.RawResponse, result.AttentionBasis, result.AttentionReason, result.AttentionEvidence);
        dbContext.DocumentAnalyses.Add(analysis);
        foreach (var rejection in result.RejectedFinancialFacts ?? Array.Empty<AiFinancialFactRejection>())
        {
            logger.LogWarning(
                "Financial fact rejected during normalization; DocumentId={DocumentId}; AssetId={AssetId}; Ticker={Ticker}; DocumentAnalysisId={DocumentAnalysisId}; Metric={Metric}; Value={Value}; Unit={Unit}; Currency={Currency}; ReferencePeriod={ReferencePeriod}; PeriodType={PeriodType}; RejectionReason={RejectionReason}; PromptVersion={PromptVersion}; Model={Model}",
                document.Id, document.AssetId, document.Asset?.Ticker, analysis.Id, rejection.Metric, rejection.Value, rejection.Unit, rejection.Currency, rejection.ReferencePeriod, rejection.PeriodType, rejection.Reason, analysis.PromptVersion, analysis.Model);
        }
        foreach (var fact in result.FinancialFacts ?? Array.Empty<AiFinancialFactResult>())
        {
            var exists = await dbContext.DocumentFinancialFacts.AnyAsync(x => x.DocumentId == document.Id && x.AssetId == document.AssetId && x.Metric == fact.Metric && x.ReferencePeriod == fact.ReferencePeriod && x.PeriodType == fact.PeriodType, cancellationToken);
            if (!exists) dbContext.DocumentFinancialFacts.Add(new DocumentFinancialFact(document.Id, document.AssetId, fact.Metric, fact.ReferencePeriod, fact.PeriodType, fact.Value, fact.Currency, fact.Unit, fact.Evidence, fact.Confidence));
        }
        await PersistEventsAndAssessmentsAsync(analysis, result.Events ?? Array.Empty<AiInvestmentEventResult>(), cancellationToken);

        document.MarkProcessed();
        job.Complete(DateTimeOffset.UtcNow);
        await SaveChangesHandlingConcurrentAssessmentsAsync(cancellationToken);
        await ReleasePdfAfterAnalysisAsync(document, cancellationToken);
        logger.LogInformation("Analise persistida com sucesso para o documento {DocumentId} e job {JobId}.", document.Id, job.Id);
    }

    [GeneratedRegex(@"(\bMESA:\s+Assumiu a presidência dos trabalhos)\s+(?:o|a)\s+Sra?\.\s+[^,.;:]{3,150}(?=,\s+que convidou\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetingChair();

    private static string HashText(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private async Task<bool> TryReuseAnalysisAsync(ProcessingJob job, Document document, CancellationToken cancellationToken, string? originalTextHash = null)
    {
        // Failed copies must not suppress analysis; only reuse a persisted result.
        if (await dbContext.DocumentAnalyses.AnyAsync(item => item.DocumentId == document.Id, cancellationToken)) return false;
        var canonical = await dbContext.Documents
            .Where(item => item.Id != document.Id && item.AssetId == document.AssetId && item.DuplicateOfDocumentId == null
                && ((document.FileHash != null && item.FileHash == document.FileHash)
                    || (document.TextHash != null && item.TextHash == document.TextHash)
                    || (originalTextHash != null && item.TextHash == originalTextHash))
                && dbContext.DocumentAnalyses.Any(analysis => analysis.DocumentId == item.Id))
            .OrderBy(item => item.DiscoveredAt).ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (canonical is null) return false;
        document.MarkDuplicate(canonical);
        job.Complete(DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        await ReleasePdfAfterAnalysisAsync(document, cancellationToken);
        logger.LogInformation("Documento {DocumentId} reutiliza a análise de {CanonicalDocumentId}.", document.Id, canonical.Id);
        return true;
    }

    private async Task ReleasePdfAfterAnalysisAsync(Document document, CancellationToken cancellationToken)
    {
        if (!retention.DeletePdfAfterAnalysis || string.IsNullOrWhiteSpace(document.FilePath)) return;
        var assetClass = document.Asset?.AssetClass ?? await dbContext.Assets.Where(x => x.Id == document.AssetId)
            .Select(x => x.AssetClass).SingleAsync(cancellationToken);
        if (DocumentClassificationPolicy.MayReportDistribution(assetClass, document.DocumentType,
            document.SourceCategory, document.SourceType, document.SourceSpecies)) return;

        var path = document.FilePath;
        var shared = await dbContext.Documents.AsNoTracking()
            .AnyAsync(item => item.Id != document.Id && item.FilePath == path, cancellationToken);
        if (!shared) await fileStorage.DeleteAsync(path, cancellationToken);

        document.ReleaseStoredFile();
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("PDF temporário liberado para o documento {DocumentId}; compartilhado={Shared}.", document.Id, shared);
    }

    private async Task SaveChangesHandlingConcurrentAssessmentsAsync(CancellationToken cancellationToken, int attempt = 1)
    {
        RemoveDuplicatePendingAssessments(dbContext);

        try
        {
            await PostgresTransientFailure.SaveChangesWithDeadlockRetryAsync(dbContext, cancellationToken);
        }
        catch (DbUpdateException exception) when (IsPortfolioAssessmentUniqueViolation(exception))
        {
            var pendingAssessments = dbContext.ChangeTracker.Entries<PortfolioAssessment>()
                .Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity)
                .ToList();

            if (pendingAssessments.Count == 0) throw;

            foreach (var assessment in pendingAssessments) dbContext.Entry(assessment).State = EntityState.Detached;
            foreach (var assessment in pendingAssessments
                         .GroupBy(item => new { item.PortfolioId, item.InvestmentEventId, item.PortfolioSnapshotKey, item.TargetAllocationKey, item.AssessmentVersion })
                         .Select(group => group.First())
                         .OrderBy(item => item.PortfolioId)
                         .ThenBy(item => item.InvestmentEventId))
            {
                var alreadyPersisted = await dbContext.PortfolioAssessments.AnyAsync(item =>
                    item.PortfolioId == assessment.PortfolioId
                    && item.InvestmentEventId == assessment.InvestmentEventId
                    && item.PortfolioSnapshotKey == assessment.PortfolioSnapshotKey
                    && item.TargetAllocationKey == assessment.TargetAllocationKey
                    && item.AssessmentVersion == assessment.AssessmentVersion, cancellationToken);
                if (!alreadyPersisted) dbContext.PortfolioAssessments.Add(assessment);
            }
            logger.LogInformation("Avaliação de carteira concorrente ignorada; o registro já existente foi preservado.");
            try
            {
                await PostgresTransientFailure.SaveChangesWithDeadlockRetryAsync(dbContext, cancellationToken);
            }
            catch (DbUpdateException retryException) when (IsPortfolioAssessmentUniqueViolation(retryException))
            {
                // The winner may have been inserted between AnyAsync and this retry.
                // Re-enter the same reconciliation path so this second race is also
                // treated as an idempotent concurrent write.
                if (attempt >= 3) throw;
                await SaveChangesHandlingConcurrentAssessmentsAsync(cancellationToken, attempt + 1);
            }
        }
    }

    internal static void RemoveDuplicatePendingAssessments(PrumoDbContext dbContext)
    {
        var duplicatePendingAssessments = dbContext.ChangeTracker.Entries<PortfolioAssessment>()
            .Where(entry => entry.State == EntityState.Added)
            .GroupBy(entry => new
            {
                entry.Entity.PortfolioId,
                entry.Entity.InvestmentEventId,
                entry.Entity.PortfolioSnapshotKey,
                entry.Entity.TargetAllocationKey,
                entry.Entity.AssessmentVersion
            })
            .SelectMany(group => group.Skip(1))
            .ToList();

        foreach (var entry in duplicatePendingAssessments) entry.State = EntityState.Detached;
    }

    private static bool IsPortfolioAssessmentUniqueViolation(DbUpdateException exception)
        => exception.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: not null } postgresException
            && postgresException.ConstraintName.StartsWith("IX_PortfolioAssessments_", StringComparison.Ordinal);

    private async Task EnsureExistingAnalysisFeedsRadarAsync(DocumentAnalysis analysis, CancellationToken cancellationToken)
    {
        if (analysis.Importance is not (AnalysisImportance.Critical or AnalysisImportance.Relevant)) return;
        var existingEvents = await dbContext.InvestmentEvents.Include(item => item.AffectedAssets).Where(item => item.DocumentAnalysisId == analysis.Id).ToListAsync(cancellationToken);
        if (existingEvents.Count > 0)
        {
            var replay = existingEvents.Select(item => new AiInvestmentEventResult(
                item.EventType,
                item.OccurredAt,
                item.Summary,
                item.Facts,
                item.AffectedAssets.Select(asset => asset.Ticker).ToArray(), item.RadarDetails)).ToArray();
            await PersistEventsAndAssessmentsAsync(analysis, replay, cancellationToken);
            return;
        }
        var document = analysis.Document;
        var ticker = document?.Asset?.Ticker;
        if (document is null || string.IsNullOrWhiteSpace(ticker)) return;
        await PersistEventsAndAssessmentsAsync(analysis, new[]
        {
            new AiInvestmentEventResult(InvestmentEventType.Other, document.PublishedAt, analysis.Summary, Array.Empty<string>(), new[] { ticker })
        }, cancellationToken);
        logger.LogInformation("Evento documental reconstruído para análise já persistida {AnalysisId}.", analysis.Id);
    }

    private async Task PersistEventsAndAssessmentsAsync(DocumentAnalysis analysis, IReadOnlyList<AiInvestmentEventResult> results, CancellationToken cancellationToken)
    {
        if (results.Count == 0 && analysis.Importance is AnalysisImportance.Critical or AnalysisImportance.Relevant)
        {
            var analyzedDocument = await dbContext.Documents.Include(document => document.Asset).SingleAsync(document => document.Id == analysis.DocumentId, cancellationToken);
            var ticker = analyzedDocument.Asset?.Ticker;
            if (!string.IsNullOrWhiteSpace(ticker))
            {
                results = new[]
                {
                    new AiInvestmentEventResult(InvestmentEventType.Other, analyzedDocument.PublishedAt, analysis.Summary, Array.Empty<string>(), new[] { ticker })
                };
                logger.LogInformation("Nenhum evento estruturado foi retornado; criado evento documental para {DocumentId}.", analysis.DocumentId);
            }
        }
        // Keep the tracked instances so the many-to-many event relation does not
        // attach a second Asset object with the same key.
        var knownAssets = await dbContext.Assets.ToListAsync(cancellationToken);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-180);
        var documentAssetId = await dbContext.Documents.Where(d => d.Id == analysis.DocumentId).Select(d => d.AssetId).SingleAsync(cancellationToken);
        var recentEvents = await dbContext.InvestmentEvents.Include(e => e.AffectedAssets)
            .Where(e => e.CreatedAt >= cutoff && e.DocumentAnalysisId != analysis.Id && e.AffectedAssets.Any(a => a.Id == documentAssetId))
            .OrderByDescending(e => e.CreatedAt).Take(500).ToListAsync(cancellationToken);
        var ambiguousOperations = results.Where(r => r.RadarDetails?.OperationId is not null)
            .GroupBy(r => $"{r.EventType}|{r.RadarDetails!.OperationId!.ToUpperInvariant()}")
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var result in results)
        {
            var eventTickers = DocumentEventAssetResolver.MergeExplicitTickers(result.AffectedAssets, result.Summary, result.Facts, knownAssets);
            var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{result.EventType}|{result.OccurredAt:O}|{result.Summary.Trim()}|{string.Join("|", result.Facts)}"))).ToLowerInvariant();
            var investmentEvent = await dbContext.InvestmentEvents.Include(x => x.AffectedAssets).SingleOrDefaultAsync(x => x.DocumentAnalysisId == analysis.Id && x.Fingerprint == fingerprint, cancellationToken);
            if (investmentEvent is null)
            {
                investmentEvent = new InvestmentEvent(analysis.Id, result.EventType, result.OccurredAt, result.Summary, result.Facts);
                var assets = knownAssets.Where(x => eventTickers.Contains(x.Ticker, StringComparer.OrdinalIgnoreCase));
                investmentEvent.AffectedAssets.AddRange(assets);
                if (analysis.PromptVersion == DocumentAnalysisPrompt.GlobalVersion)
                {
                    var details = result.RadarDetails ?? new RadarEventDetails(Importance: analysis.Importance.ToString());
                    if (!ambiguousOperations.Contains($"{result.EventType}|{details.OperationId?.ToUpperInvariant()}")
                        && result.Facts.All(f => RadarEventPolicy.IsLiteral(details.Evidence ?? "", f)))
                        details = RadarEventPolicy.Classify(details, result.EventType, investmentEvent.AffectedAssets.Select(a => a.Id), recentEvents);
                    investmentEvent.SetRadarDetails(details);
                }
                investmentEvent.Evidence.Add(new InvestmentEventEvidence(investmentEvent.Id, analysis.Id, analysis.DocumentId, investmentEvent.RadarDetails?.Evidence ?? "Análise estruturada do documento"));
                dbContext.InvestmentEvents.Add(investmentEvent);
            }
            else
            {
                var existingAssetIds = investmentEvent.AffectedAssets.Select(x => x.Id).ToHashSet();
                investmentEvent.AffectedAssets.AddRange(knownAssets.Where(x => eventTickers.Contains(x.Ticker, StringComparer.OrdinalIgnoreCase) && !existingAssetIds.Contains(x.Id)));
            }

            var assetIds = investmentEvent.AffectedAssets.Select(x => x.Id).ToArray();
            if (assetIds.Length == 0) continue;
            var portfolios = await dbContext.Portfolios.Include(x => x.Positions).ThenInclude(x => x.Asset).Where(x => x.Positions.Any(p => assetIds.Contains(p.AssetId) && p.Quantity > 0)).ToListAsync(cancellationToken);
            foreach (var portfolio in portfolios.OrderBy(x => x.Id))
            {
                var targets = await dbContext.TargetAllocations.Where(x => x.PortfolioId == portfolio.Id).ToListAsync(cancellationToken);
                var targetKey = TargetAllocationKeyCalculator.Calculate(targets);
                var health = targetKey is null ? null : new PortfolioHealthCalculator().Calculate(portfolio, targets);
                var relevantPositions = portfolio.Positions
                    .Where(x => assetIds.Contains(x.AssetId) && x.Quantity > 0)
                    .Select(x => new RelevantPositionContext(x.AssetId, x.Asset?.Ticker ?? string.Empty, x.Asset?.AssetClass ?? AssetClass.Other, x.CurrentValue ?? 0, x.PortfolioWeight))
                    .ToList();
                var output = portfolioImpactAssessmentService.AssessPortfolioImpact(new PortfolioImpactAssessmentContext(investmentEvent, portfolio, relevantPositions, health, RadarEventPolicy.Importance(investmentEvent, analysis.Importance), analysis.RequiresAction, analysis.SuggestedAction));
                var assessmentVersion = portfolioImpactAssessmentService.Version;
                var portfolioSnapshotKey = PortfolioSnapshotKeyCalculator.Calculate(portfolio);
                if (await dbContext.PortfolioAssessments.AnyAsync(x => x.PortfolioId == portfolio.Id && x.InvestmentEventId == investmentEvent.Id && x.PortfolioSnapshotKey == portfolioSnapshotKey && x.TargetAllocationKey == targetKey && x.AssessmentVersion == assessmentVersion, cancellationToken)) continue;
                logger.LogInformation("PortfolioAssessment reevaluation requested PortfolioId={PortfolioId} AssessmentVersion={AssessmentVersion} PortfolioSnapshotKey={PortfolioSnapshotKey} InvestmentEventId={InvestmentEventId} InvestmentEventVersion={InvestmentEventVersion}", portfolio.Id, assessmentVersion, portfolioSnapshotKey, investmentEvent.Id, investmentEvent.Version);
                var previous = investmentEvent.RadarDetails is { Novelty: "Repeat", PreviousEventId: not null } repeat
                    ? await dbContext.PortfolioAssessments.Where(a => a.PortfolioId == portfolio.Id && a.InvestmentEventId == repeat.PreviousEventId).OrderByDescending(a => a.GeneratedAt).FirstOrDefaultAsync(cancellationToken) : null;
                dbContext.PortfolioAssessments.Add(new PortfolioAssessment(portfolio.Id, investmentEvent.Id, output.AttentionPriority, output.ActionRequirement, output.CapitalDecisionImpact, previous?.Status ?? AssessmentStatus.Detected, previous?.UserState ?? AssessmentUserState.Unread, output.Summary, output.WhyItMatters, output.SuggestedBehavior, output.Confidence, targetKey, portfolioImpactAssessmentService.Version, portfolioSnapshotKey, investmentEvent.Version));
            }
        }
    }

    private async Task<PortfolioAnalysisContext> BuildDocumentContextAsync(Document document, CancellationToken cancellationToken)
    {
        var asset = await dbContext.Assets.AsNoTracking().SingleOrDefaultAsync(item => item.Id == document.AssetId, cancellationToken)
            ?? throw new InvalidOperationException("Ativo do documento nao encontrado.");

        // Document analysis is global. Never load a portfolio here: the same
        // analysis can be consumed by multiple portfolios and users.
        return new PortfolioAnalysisContext(
            Guid.Empty, string.Empty, 0, 0, asset.Ticker, asset.AssetType.ToString(), asset.Sector,
            0, 0, null, null, 0, Array.Empty<PortfolioAnalysisPositionContext>(), 0, 0,
            document.DocumentType, document.PublishedAt, document.SourceName,
            document.SourceCategory, document.SourceType, document.SourceSpecies);
    }
}
