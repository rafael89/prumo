using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Infrastructure.Migrations;

[DbContext(typeof(PrumoDbContext))]
[Migration("20261215190000_ResumeInterruptedDownloads")]
public sealed class ResumeInterruptedDownloads : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            -- Keep the three attempts already spent. Only resume the latest job per document.
            WITH latest AS (
                SELECT DISTINCT ON (j."DocumentId") j."Id", j."DocumentId"
                FROM "ProcessingJobs" j
                WHERE j."CompletedAt" >= now() - interval '7 days'
                ORDER BY j."DocumentId", j."CompletedAt" DESC, j."Id" DESC
            ), resumed AS (
                UPDATE "ProcessingJobs" j
                SET "Status" = 0, "StartedAt" = NULL, "CompletedAt" = NULL,
                    "AvailableAt" = greatest(now(), j."CompletedAt" + interval '15 minutes')
                FROM latest l JOIN "Documents" d ON d."Id" = l."DocumentId"
                WHERE j."Id" = l."Id" AND j."Status" = 3 AND j."JobType" = 0 AND j."Attempts" = 3
                  AND j."LastError" ~ '^Falha no download; .*; HTTP (502|503|504|520);'
                  AND d."ProcessingStatus" = 5 AND d."FilePath" IS NULL AND d."DownloadUrl" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "PortfolioPositions" p
                              WHERE p."AssetId" = d."AssetId" AND p."Quantity" > 0)
                  AND NOT EXISTS (SELECT 1 FROM "ProcessingJobs" active
                                  WHERE active."DocumentId" = d."Id" AND active."Status" IN (0, 1))
                RETURNING j."DocumentId"
            )
            UPDATE "Documents" d SET "ProcessingStatus" = 0
            FROM resumed WHERE d."Id" = resumed."DocumentId";

            -- Older workers marked documents as failed even with retries still queued.
            UPDATE "Documents" d
            SET "ProcessingStatus" = CASE WHEN d."FilePath" IS NULL THEN 0 ELSE 2 END
            WHERE d."ProcessingStatus" = 5 AND EXISTS (
                SELECT 1 FROM "ProcessingJobs" j
                WHERE j."DocumentId" = d."Id" AND j."Status" = 0 AND j."LastError" IS NOT NULL
            );
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A resumed job may already have downloaded or analyzed the document.
    }
}
