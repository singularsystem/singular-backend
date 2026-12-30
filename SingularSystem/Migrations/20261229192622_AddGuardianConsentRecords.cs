using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class AddGuardianConsentRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GuardianConsentRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StudentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    LegalBasis = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    GuardianName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    GuardianRelationship = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    GuardianDocumentHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ConsentTermVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    GrantedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevocationReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    EvidenceAttachmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RecordedByUserId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RecordedFromIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuardianConsentRecords", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuardianConsentRecords_StudentId_GrantedAtUtc",
                table: "GuardianConsentRecords",
                columns: new[] { "StudentId", "GrantedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_GuardianConsentRecords_TenantId_StudentId",
                table: "GuardianConsentRecords",
                columns: new[] { "TenantId", "StudentId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuardianConsentRecords");
        }
    }
}
