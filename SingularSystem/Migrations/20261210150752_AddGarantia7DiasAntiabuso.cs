using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class AddGarantia7DiasAntiabuso : Migration
    {
        /// <summary>
        /// SQL idempotente de backfill de FirstActivatedAt (Req 1.15):
        /// preenche apenas linhas com FirstActivatedAt IS NULL usando o menor StartDate
        /// entre todas as assinaturas do mesmo Tenant. Compatível com SQL Server e SQLite.
        /// </summary>
        public const string BackfillFirstActivatedAtSql = @"
UPDATE PlanSubscriptions
SET FirstActivatedAt = (
    SELECT MIN(p2.StartDate)
    FROM PlanSubscriptions p2
    WHERE p2.TenantId = PlanSubscriptions.TenantId
)
WHERE FirstActivatedAt IS NULL;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FirstActivatedAt",
                table: "PlanSubscriptions",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BlockedPurchases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    HashCpf = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    MatchedRefundRecordId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    BlockedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RefundedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReleasedOrRefundedBy = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    SupportAlertSent = table.Column<bool>(type: "bit", nullable: false),
                    CheckoutAuditEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ProvisionedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProvisionedTenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    ProvisionedByAdminUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockedPurchases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BlockReleaseGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    HashCpf = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    AdminUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    GrantedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockReleaseGrants", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RefundRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    HashCpf = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    EmailDomain = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    Origin = table.Column<int>(type: "int", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RefundSeriesAlerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyType = table.Column<int>(type: "int", nullable: false),
                    KeyValue = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    RefundCount = table.Column<int>(type: "int", nullable: false),
                    ExternalOrderIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    FirstRefundAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastRefundAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundSeriesAlerts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TrialQuotaCountedKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    CountingKeyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrialQuotaCountedKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TrialQuotaCounters",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    OperationType = table.Column<int>(type: "int", nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrialQuotaCounters", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TrialQuotaReservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    OperationType = table.Column<int>(type: "int", nullable: false),
                    CountingKeyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    State = table.Column<int>(type: "int", nullable: false),
                    ReservedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrialQuotaReservations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BlockedPurchases_ExternalOrderId",
                table: "BlockedPurchases",
                column: "ExternalOrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BlockedPurchases_HashCpf_RefundedAtUtc_ProvisionedAtUtc",
                table: "BlockedPurchases",
                columns: new[] { "HashCpf", "RefundedAtUtc", "ProvisionedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_BlockReleaseGrants_HashCpf_GrantedAtUtc",
                table: "BlockReleaseGrants",
                columns: new[] { "HashCpf", "GrantedAtUtc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_RefundRecords_EmailDomain_OccurredAtUtc",
                table: "RefundRecords",
                columns: new[] { "EmailDomain", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundRecords_ExternalOrderId",
                table: "RefundRecords",
                column: "ExternalOrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RefundRecords_HashCpf_OccurredAtUtc",
                table: "RefundRecords",
                columns: new[] { "HashCpf", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RefundSeriesAlerts_KeyType_KeyValue",
                table: "RefundSeriesAlerts",
                columns: new[] { "KeyType", "KeyValue" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrialQuotaCountedKeys_TenantId_CountingKeyHash",
                table: "TrialQuotaCountedKeys",
                columns: new[] { "TenantId", "CountingKeyHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrialQuotaCounters_TenantId_OperationType",
                table: "TrialQuotaCounters",
                columns: new[] { "TenantId", "OperationType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrialQuotaReservations_TenantId_CountingKeyHash_State",
                table: "TrialQuotaReservations",
                columns: new[] { "TenantId", "CountingKeyHash", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_TrialQuotaReservations_TenantId_OperationType_State_ExpiresAtUtc",
                table: "TrialQuotaReservations",
                columns: new[] { "TenantId", "OperationType", "State", "ExpiresAtUtc" });

            migrationBuilder.Sql(BackfillFirstActivatedAtSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BlockedPurchases");

            migrationBuilder.DropTable(
                name: "BlockReleaseGrants");

            migrationBuilder.DropTable(
                name: "RefundRecords");

            migrationBuilder.DropTable(
                name: "RefundSeriesAlerts");

            migrationBuilder.DropTable(
                name: "TrialQuotaCountedKeys");

            migrationBuilder.DropTable(
                name: "TrialQuotaCounters");

            migrationBuilder.DropTable(
                name: "TrialQuotaReservations");

            migrationBuilder.DropColumn(
                name: "FirstActivatedAt",
                table: "PlanSubscriptions");
        }
    }
}
