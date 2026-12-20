using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Infrastructure.Migrations;

[DbContext(typeof(PrumoDbContext))]
[Migration("20261220160000_ResumeTimedOutDownloads")]
public sealed class ResumeTimedOutDownloads : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            WITH latest AS (
                SELECT DISTINCT ON ("DocumentId") "Id", "DocumentId"
                FROM "ProcessingJobs"
                WHERE "CompletedAt" >= now() - interval '7 days'
                ORDER BY "DocumentId", "CompletedAt" DESC, "Id" DESC
            ), resumed AS (
                UPDATE "ProcessingJobs" j
                SET "Status" = 0, "StartedAt" = NULL, "CompletedAt" = NULL,
                    "AvailableAt" = greatest(now(), j."CompletedAt" + interval '15 minutes')
                FROM latest l JOIN "Documents" d ON d."Id" = l."DocumentId"
                WHERE j."Id" = l."Id" AND j."Status" = 3 AND j."JobType" = 0 AND j."Attempts" = 3
                  AND j."LastError" = 'O download do documento excedeu o tempo limite.'
                  AND d."ProcessingStatus" = 5 AND d."FilePath" IS NULL AND d."DownloadUrl" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "PortfolioPositions" p
                              WHERE p."AssetId" = d."AssetId" AND p."Quantity" > 0)
                  AND NOT EXISTS (SELECT 1 FROM "ProcessingJobs" active
                                  WHERE active."DocumentId" = d."Id" AND active."Status" IN (0, 1))
                RETURNING j."DocumentId"
            )
            UPDATE "Documents" d SET "ProcessingStatus" = 0
            FROM resumed WHERE d."Id" = resumed."DocumentId";
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A resumed job may already have downloaded or analyzed the document.
    }
}
