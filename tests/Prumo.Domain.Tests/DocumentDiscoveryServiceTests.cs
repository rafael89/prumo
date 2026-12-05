using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.DocumentSources;
using Prumo.Infrastructure.MarketData;
using Prumo.Infrastructure.Persistence;
using Prumo.Worker;

namespace Prumo.Domain.Tests;

public sealed class DocumentDiscoveryServiceTests
{
    private static readonly DateTimeOffset From = new(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2026, 8, 31, 23, 59, 59, TimeSpan.Zero);

    [Fact]
    public async Task Persists_only_candidates_inside_interval_and_is_idempotent()
    {
        await using var db = CreateDb();
        var asset = AddPositionedAsset(db, "AAA3");
        var source = new FakeDocumentSource(
            Candidate(asset, "inside", From.AddDays(4)),
            Candidate(asset, "outside", To.AddSeconds(1)));
        var service = CreateService(db, source);

        var first = await service.DiscoverAsync(From, To, TestContext.Current.CancellationToken);
        var second = await service.DiscoverAsync(From, To, TestContext.Current.CancellationToken);

        Assert.Equal(1, first.NewDocuments);
        Assert.Equal(0, first.ExistingDocuments);
        Assert.Equal(1, second.ExistingDocuments);
        Assert.Single(db.Documents);
        Assert.Single(db.ProcessingJobs);
        Assert.Equal(From, source.LastFrom);
        Assert.Equal(To, source.LastTo);
    }

    [Fact]
    public async Task Supports_multiple_assets_and_preserves_document_classification()
    {
        await using var db = CreateDb();
        var firstAsset = AddPositionedAsset(db, "AAA3");
        var secondAsset = AddPositionedAsset(db, "BBB3");
        var source = new FakeDocumentSource(
            Candidate(firstAsset, "relevant", From.AddDays(1), DocumentType.RelevantFact),
            Candidate(secondAsset, "communication", From.AddDays(2), DocumentType.Communication));

        var result = await CreateService(db, source).DiscoverAsync(From, To, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.NewDocuments);
        Assert.Equal(2, db.Documents.Count());
        Assert.Contains(db.Documents, document => document.DocumentType == DocumentType.RelevantFact);
        Assert.Contains(db.Documents, document => document.DocumentType == DocumentType.Communication);
    }

    [Fact]
    public async Task Regular_discovery_backfills_recent_distribution_sources_and_recovers_released_files_once()
    {
        await using var db = CreateDb();
        var asset = AddPositionedAsset(db, "TAEE11");
        var earlier = From.AddMonths(-3);
        var existing = new Document(asset.Id, DocumentType.Other, earlier, "Test source", "notice",
            "https://example.test/notice", "notice", "https://example.test/notice.pdf", "Aviso aos Acionistas");
        existing.MarkDownloaded("notice.pdf", "file-hash");
        existing.MarkProcessed();
        existing.ReleaseStoredFile();
        db.Documents.Add(existing);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
        var source = new FakeDocumentSource(
            Candidate(asset, "fact", earlier, DocumentType.RelevantFact),
            Candidate(asset, "unrelated", earlier, DocumentType.Communication),
            Candidate(asset, "too-old", To.AddMonths(-7), DocumentType.RelevantFact));
        var service = CreateService(db, source);
        var ct = TestContext.Current.CancellationToken;

        await service.DiscoverAsync(From, To, ct, includeRecentDistributions: true);
        await service.DiscoverAsync(From, To, ct, includeRecentDistributions: true);

        Assert.Equal(To.AddMonths(-6), source.LastFrom);
        Assert.Equal(new[] { "fact", "notice" }, db.Documents.OrderBy(x => x.SourceIdentifier).Select(x => x.SourceIdentifier).ToArray());
        Assert.Equal(2, db.ProcessingJobs.Count());
        Assert.Single(db.ProcessingJobs, job => job.DocumentId == existing.Id);
    }

    [Fact]
    public async Task Source_failure_is_propagated_and_does_not_persist_partial_documents()
    {
        await using var db = CreateDb();
        AddPositionedAsset(db, "AAA3");
        var source = new FakeDocumentSource { Failure = new InvalidOperationException("source failure") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(db, source).DiscoverAsync(From, To, TestContext.Current.CancellationToken));
        Assert.Empty(db.Documents);
        Assert.Empty(db.ProcessingJobs);
    }

    [Theory]
    [InlineData("Anúncio de Início")]
    [InlineData("Anúncio de Encerramento")]
    [InlineData("Instrumento Particular de Emissão de Novas Cotas")]
    [InlineData("Prospecto Definitivo")]
    [InlineData("Lâmina da Oferta")]
    [InlineData("Boletim de Subscrição")]
    public async Task Keeps_operational_issuance_document_without_downloading_or_analyzing(string sourceType)
    {
        await using var db = CreateDb();
        var asset = AddPositionedAsset(db, "AAA3");
        var source = new FakeDocumentSource(new DocumentCandidate(
            asset.Ticker,
            DocumentType.Other,
            From.AddDays(3),
            "issuance-start",
            "https://example.test/issuance-start",
            "https://example.test/issuance-start.pdf",
            "Ofertas Públicas",
            sourceType,
            null));

        var result = await CreateService(db, source).DiscoverAsync(From, To, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.NewDocuments);
        Assert.Empty(db.ProcessingJobs);
        var document = Assert.Single(db.Documents);
        Assert.Equal(DocumentProcessingStatus.Ignored, document.ProcessingStatus);
        Assert.Equal("Documento operacional de emissão; mantido apenas como histórico e não enviado para análise.", document.IgnoredReason);
    }

    [Fact]
    public async Task Keeps_voting_map_as_history_and_queues_all_material_facts_for_same_asset()
    {
        await using var db = CreateDb();
        var asset = AddPositionedAsset(db, "TAEE11");
        var source = new FakeDocumentSource(
            new DocumentCandidate(asset.Ticker, DocumentType.Other, From.AddDays(3), "map", "https://example.test/map", "https://example.test/map.pdf", "Assembleia", "AGE", "Mapa final de votação detalhado"),
            Candidate(asset, "fact-1", From.AddDays(3), DocumentType.RelevantFact),
            Candidate(asset, "fact-2", From.AddDays(3), DocumentType.RelevantFact));
        var service = CreateService(db, source);

        var first = await service.DiscoverAsync(From, To, TestContext.Current.CancellationToken);
        await service.DiscoverAsync(From, To, TestContext.Current.CancellationToken);

        Assert.Equal(3, first.NewDocuments);
        Assert.Equal(3, db.Documents.Count());
        var ignored = Assert.Single(db.Documents, document => document.ProcessingStatus == DocumentProcessingStatus.Ignored);
        Assert.Contains("votação", ignored.IgnoredReason);
        Assert.Equal(2, db.ProcessingJobs.Count());
        Assert.DoesNotContain(db.ProcessingJobs, job => job.DocumentId == ignored.Id);
    }

    [Fact]
    public async Task Keeps_confirmed_event_invitation_without_skipping_other_market_communications()
    {
        await using var db = CreateDb();
        var asset = AddPositionedAsset(db, "HGLG11");
        var invitation = Candidate(asset, "1402617", From.AddDays(3), DocumentType.Communication) with
        {
            SourceCategory = "Comunicado ao Mercado",
            SourceType = "Outros Comunicados Não Considerados Fatos Relevantes"
        };
        var other = invitation with { SourceIdentifier = "other", SourceUrl = "https://example.test/other" };
        var source = new FakeDocumentSource(invitation, other) { Name = "CVM/FNET" };

        await CreateService(db, source).DiscoverAsync(From, To, TestContext.Current.CancellationToken);

        var ignored = Assert.Single(db.Documents, document => document.ProcessingStatus == DocumentProcessingStatus.Ignored);
        Assert.Equal("1402617", ignored.SourceIdentifier);
        var job = Assert.Single(db.ProcessingJobs);
        Assert.Equal("other", db.Documents.Single(document => document.Id == job.DocumentId).SourceIdentifier);
    }

    private static DocumentDiscoveryService CreateService(PrumoDbContext db, FakeDocumentSource source)
    {
        var enrichment = new CvmFiiCnpjEnrichmentService(
            db,
            new HttpClient(new NoopHandler()),
            Options.Create(new CvmFnetOptions()),
            NullLogger<CvmFiiCnpjEnrichmentService>.Instance);
        return new(db, source, enrichment, NullLogger<DocumentDiscoveryService>.Instance);
    }

    private static PrumoDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<PrumoDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new(options);
    }

    private static Asset AddPositionedAsset(PrumoDbContext db, string ticker)
    {
        var asset = new Asset(ticker, ticker, AssetType.Stock, null, AssetClass.BrazilianStock, "11.111.111/0001-11");
        var portfolio = new Portfolio("Test portfolio");
        db.Assets.Add(asset);
        db.Portfolios.Add(portfolio);
        db.PortfolioPositions.Add(new PortfolioPosition(portfolio.Id, asset.Id, 1, 10, 10));
        db.SaveChanges();
        return asset;
    }

    private static DocumentCandidate Candidate(Asset asset, string id, DateTimeOffset publishedAt, DocumentType type = DocumentType.Other)
        => new(asset.Ticker, type, publishedAt, id, $"https://example.test/{id}", $"https://example.test/{id}.pdf");

    private sealed class FakeDocumentSource(params DocumentCandidate[] candidates) : IDocumentSource
    {
        private readonly IReadOnlyList<DocumentCandidate> candidates = candidates;
        public string Name { get; init; } = "Test source";
        public Exception? Failure { get; init; }
        public DateTimeOffset? LastFrom { get; private set; }
        public DateTimeOffset? LastTo { get; private set; }

        public Task<IReadOnlyList<DocumentCandidate>> FindAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken = default)
            => Task.FromResult(candidates);

        public Task<IReadOnlyList<DocumentCandidate>> FindAsync(IReadOnlyCollection<DocumentSourceAsset> assets, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
        {
            LastFrom = from;
            LastTo = to;
            if (Failure is not null) return Task.FromException<IReadOnlyList<DocumentCandidate>>(Failure);
            return Task.FromResult(candidates);
        }
    }

    private sealed class NoopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
