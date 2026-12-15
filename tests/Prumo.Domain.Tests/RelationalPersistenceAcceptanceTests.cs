using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Prumo.Api.Controllers;
using Prumo.Api.Models;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Domain.Tests;

public sealed class RelationalPersistenceAcceptanceTests
{
    [RelationalFact]
    public async Task Document_years_scope_totals_pages_filters_and_reprocessing_by_publication_date()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_document_years_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection))
            await create.ExecuteNonQueryAsync(ct);
        try
        {
            admin.Database = database;
            await using var db = CreateDb(admin.ConnectionString);
            await db.Database.MigrateAsync(ct);
            var portfolio = new Portfolio("Anos");
            var asset = new Asset("TEST11", "Teste", AssetType.Fii, null);
            var other = new Asset("OUTR3", "Fora da carteira", AssetType.Stock, null);
            portfolio.Positions.Add(new(portfolio.Id, asset.Id, 1, 100, 100));
            db.AddRange(asset, other, portfolio);
            var january = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
            Document Seed(Asset owner, DateTimeOffset publishedAt, bool failed = false)
            {
                var doc = new Document(owner.Id, DocumentType.Communication, publishedAt, "CVM", null,
                    "https://example.test/document", Guid.NewGuid().ToString());
                db.Add(doc);
                if (failed)
                {
                    doc.MarkError();
                    var job = new ProcessingJob(doc.Id, ProcessingJobType.DownloadDocument, january);
                    job.Start(january);
                    job.MarkFailedPermanently(january, "HTTP 502");
                    db.Add(job);
                }
                return doc;
            }
            Seed(other, january.AddYears(-2));
            for (var i = 1; i <= 10; i++) Seed(asset, january.AddDays(-i));
            var december = Seed(asset, january.AddSeconds(-1), failed: true);
            var newYear = Seed(asset, january, failed: true);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            var api = new DocumentsController(db);
            var years = Assert.IsType<List<DocumentYearResponse>>(Assert.IsType<OkObjectResult>(
                (await api.GetDocumentYears(portfolio.Id, ct)).Result).Value);
            Assert.Equal(new[] { new DocumentYearResponse(2027, 1), new DocumentYearResponse(2026, 11) }, years);

            async Task<PaginatedResponse<DocumentResponse>> Page(int? year, int page = 1, DocumentProcessingStatus? status = null) =>
                Assert.IsType<PaginatedResponse<DocumentResponse>>(Assert.IsType<OkObjectResult>(
                    (await api.GetPortfolioDocuments(portfolio.Id, page, asset: "test", status: status,
                        type: DocumentType.Communication, cancellationToken: ct, year: year)).Result).Value);
            Assert.Equal(12, (await Page(null)).TotalItems);
            var first = await Page(2026);
            Assert.Equal(11, first.TotalItems);
            Assert.Equal(2, first.TotalPages);
            Assert.Equal(december.Id, first.Items[0].Id);
            Assert.Single((await Page(2026, page: 2)).Items);
            Assert.Single((await Page(2026, status: DocumentProcessingStatus.Error)).Items);
            Assert.Equal(newYear.Id, Assert.Single((await Page(2027)).Items).Id);
            Assert.Empty((await Page(2028)).Items);
            Assert.IsType<BadRequestObjectResult>((await api.GetPortfolioDocuments(portfolio.Id, year: 0, cancellationToken: ct)).Result);

            async Task<ProcessingStatusResponse> Status(int year) => Assert.IsType<ProcessingStatusResponse>(
                Assert.IsType<OkObjectResult>((await api.GetDocumentProcessingStatus(portfolio.Id, ct, year)).Result).Value);
            Assert.Equal(1, (await Status(2026)).FailedCount);
            await api.ReprocessFailedDocuments(portfolio.Id, new("502", 2027), ct);
            Assert.Equal(1, (await Status(2027)).ActiveCount);
            Assert.Equal(1, (await Status(2026)).FailedCount);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [RelationalFact]
    public async Task PostgreSql_clean_migrations_and_external_snapshot_round_trip()
    {

        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_acceptance_{Guid.NewGuid():N}";
        await using var adminConnection = new NpgsqlConnection(admin.ConnectionString);
        await adminConnection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", adminConnection)) await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString;
            await using var db = CreateDb(connection);
            await db.Database.MigrateAsync();
            Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());

            var portfolio = new Portfolio("relational");
            var asset = new Asset("KNOWN3", "Known", AssetType.Stock, null);
            var guidance = new PersistedContributionGuidance(portfolio.Id, 100, "s", "t", "i", "R16.5D", "test", "test", "Available", "r", "{}");
            var identity = CandidateIdentity.FromExternal(new("Brapi", "EXT11", "B3", AssetType.Stock));
            guidance.ReplaceAllocations(new[] { new PersistedContributionGuidanceAllocation(guidance.Id, identity.Key.Value, "Brapi", "EXT11", "External", AssetClass.BrazilianStock, AssetType.Stock, "B3", "BRL", null, "verified", 100, "r", .9m, "[]") });
            db.AddRange(portfolio, asset, guidance);
            await db.SaveChangesAsync();

            await using var fresh = CreateDb(connection);
            var stored = await fresh.ContributionGuidanceAllocations.SingleAsync();
            Assert.Equal(identity.Key.Value, stored.CandidateKey);
            Assert.Equal("EXT11", stored.Ticker);
            Assert.Equal(100, stored.Amount);
            Assert.True(await fresh.Assets.AnyAsync(x => x.Ticker == "KNOWN3"));

            var first = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Buy, DateTimeOffset.UtcNow, guidance.Id, 100);
            db.PortfolioTransactions.Add(first);
            await db.SaveChangesAsync();
            var duplicate = new PortfolioTransaction(portfolio.Id, PortfolioTransactionType.Buy, DateTimeOffset.UtcNow, guidance.Id, 100);
            db.PortfolioTransactions.Add(duplicate);
            // Partial executions may share a guidance. The confirmation endpoint
            // serializes and rejects a repeated asset, rather than rejecting B after A.
            await db.SaveChangesAsync();
            Assert.Equal(2, await db.PortfolioTransactions.CountAsync());
        }
        finally
        {
            await using var terminate = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", adminConnection);
            await terminate.ExecuteNonQueryAsync();
        }
    }

    [RelationalFact]
    public async Task PostgreSql_concurrent_external_confirmations_create_one_execution()
    {
        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_concurrency_{Guid.NewGuid():N}";
        await using var adminConnection = new NpgsqlConnection(admin.ConnectionString);
        await adminConnection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", adminConnection)) await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString;
            await using (var seed = CreateDb(connection))
            {
                await seed.Database.MigrateAsync();
                var portfolio = new Portfolio("concurrency");
                var identity = CandidateIdentity.FromExternal(new("Brapi", "RACE11", "B3", AssetType.Stock));
                var guidance = new PersistedContributionGuidance(portfolio.Id, 100, "s", "t", "i", "R16.5D", "test", "test", "Available", "r", "{}");
                guidance.ReplaceAllocations(new[] { new PersistedContributionGuidanceAllocation(guidance.Id, identity.Key.Value, "Brapi", "RACE11", "Race", AssetClass.BrazilianStock, AssetType.Stock, "B3", "BRL", null, "verified", 100, "r", .9m, "[]") });
                seed.AddRange(portfolio, guidance);
                await seed.SaveChangesAsync();
                var request = new ConfirmContributionRequest(guidance.Id, new[] { new ContributionPurchaseRequest(Guid.Empty, 1, 100, identity.Key.Value) });
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = Confirm(connection, portfolio.Id, request, gate);
                var second = Confirm(connection, portfolio.Id, request, gate);
                gate.SetResult();
                var results = await Task.WhenAll(first, second);
                Assert.Equal(1, results.Count(x => x.Result is OkObjectResult));
                Assert.Equal(1, results.Count(x => x.Result is ConflictObjectResult));
            }
            await using var verify = CreateDb(connection);
            Assert.Single(await verify.Assets.Where(x => x.Ticker == "RACE11").ToListAsync());
            Assert.Single(await verify.PortfolioTransactions.ToListAsync());
        }
        finally
        {
            await using var terminate = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", adminConnection);
            await terminate.ExecuteNonQueryAsync();
        }
    }

    [RelationalFact]
    public async Task PostgreSql_confirmation_rolls_back_mid_flow_and_retry_reuses_state()
    {
        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_retry_{Guid.NewGuid():N}";
        await using var adminConnection = new NpgsqlConnection(admin.ConnectionString);
        await adminConnection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", adminConnection)) await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString;
            Guid portfolioId, guidanceId;
            var identity = CandidateIdentity.FromExternal(new("Brapi", "RETRY11", "B3", AssetType.Stock));
            await using (var seed = CreateDb(connection))
            {
                await seed.Database.MigrateAsync();
                var portfolio = new Portfolio("retry");
                var guidance = new PersistedContributionGuidance(portfolio.Id, 100, "s", "t", "i", "R16.5D", "test", "test", "Available", "r", "{}");
                guidance.ReplaceAllocations(new[] { new PersistedContributionGuidanceAllocation(guidance.Id, identity.Key.Value, "Brapi", "RETRY11", "Retry", AssetClass.BrazilianStock, AssetType.Stock, "B3", "BRL", null, "verified", 100, "r", .9m, "[]") });
                seed.AddRange(portfolio, guidance); await seed.SaveChangesAsync(); portfolioId = portfolio.Id; guidanceId = guidance.Id;
            }
            await using (var failing = CreateDb(connection, new ThrowOnSecondSaveChangesInterceptor()))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => new PortfolioTransactionsController(failing).Confirm(portfolioId, new(guidanceId, new[] { new ContributionPurchaseRequest(Guid.Empty, 1, 100, identity.Key.Value) }), CancellationToken.None));
            }
            await using (var afterFailure = CreateDb(connection))
            {
                Assert.Empty(await afterFailure.Assets.Where(x => x.Ticker == "RETRY11").ToListAsync());
                Assert.Empty(await afterFailure.PortfolioTransactions.ToListAsync());
            }
            await using (var retry = CreateDb(connection))
            {
                var result = await new PortfolioTransactionsController(retry).Confirm(portfolioId, new(guidanceId, new[] { new ContributionPurchaseRequest(Guid.Empty, 1, 100, identity.Key.Value) }), CancellationToken.None);
                Assert.IsType<OkObjectResult>(result.Result);
            }
            await using var verify = CreateDb(connection);
            Assert.Single(await verify.Assets.Where(x => x.Ticker == "RETRY11").ToListAsync());
            Assert.Single(await verify.PortfolioTransactions.Where(x => x.ContributionGuidanceId == guidanceId).ToListAsync());
        }
        finally
        {
            await using var terminate = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", adminConnection);
            await terminate.ExecuteNonQueryAsync();
        }
    }

    private static async Task<ActionResult<object>> Confirm(string connection, Guid portfolioId, ConfirmContributionRequest request, TaskCompletionSource gate)
    {
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var db = CreateDb(connection);
        return await new PortfolioTransactionsController(db).Confirm(portfolioId, request, CancellationToken.None);
    }

    private static PrumoDbContext CreateDb(string connection, params SaveChangesInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<PrumoDbContext>().UseNpgsql(connection).AddInterceptors(interceptors).Options);

    private sealed class ThrowOnSecondSaveChangesInterceptor : SaveChangesInterceptor
    {
        private int count;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref count) == 2 ? throw new InvalidOperationException("falha controlada antes do commit") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
