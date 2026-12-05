using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Infrastructure.Migrations;

[DbContext(typeof(PrumoDbContext))]
[Migration("20261205120000_IgnoreMeetTheManagersInvitations")]
public sealed class IgnoreMeetTheManagersInvitations : Migration
{
    private const string Reason = "Convite para o evento Meet the Managers Real Estate.";

    // The status values are fixed to those in use when this migration was written.
    private const string FailedInvitations = """
        d."SourceName" = 'CVM/FNET'
        AND d."SourceIdentifier" IN ('1402617', '1402622')
        AND EXISTS (
            SELECT 1 FROM "ProcessingJobs" j
            WHERE j."DocumentId" = d."Id" AND j."Status" = 3
        )
        AND NOT EXISTS (
            SELECT 1 FROM "ProcessingJobs" j
            WHERE j."DocumentId" = d."Id" AND j."Status" IN (0, 1)
        )
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql($"""
            UPDATE "Documents" d
            SET "ProcessingStatus" = 6, "IgnoredReason" = '{Reason}'
            WHERE d."ProcessingStatus" = 5 AND {FailedInvitations};
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql($"""
            UPDATE "Documents" d
            SET "ProcessingStatus" = 5, "IgnoredReason" = NULL
            WHERE d."ProcessingStatus" = 6 AND d."IgnoredReason" = '{Reason}' AND {FailedInvitations};
            """);
}
