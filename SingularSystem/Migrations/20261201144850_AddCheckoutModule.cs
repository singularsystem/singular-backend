using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CheckoutAuditEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Gateway = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    SourceIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Result = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    EncryptedPayload = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    HangfireJobId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ProcessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FailureReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckoutAuditEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CheckoutProductPlanMap",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Gateway = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ProductId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    PlanType = table.Column<int>(type: "int", nullable: false),
                    QuotaDocuments = table.Column<int>(type: "int", nullable: false),
                    DefaultMaxUsers = table.Column<int>(type: "int", nullable: true),
                    Role = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    PeriodMonths = table.Column<int>(type: "int", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckoutProductPlanMap", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProcessedCheckoutEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Gateway = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    HangfireJobId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    ProvisionedUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcessedCheckoutEvents", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "CheckoutProductPlanMap",
                columns: new[] { "Id", "DefaultMaxUsers", "Gateway", "PeriodMonths", "PlanType", "ProductId", "QuotaDocuments", "Role" },
                values: new object[,]
                {
                    { new Guid("c4000001-0000-4000-8000-000000000001"), 0, "Kiwify", 1, 1, "kiwify-plan-standard", 5, "AutonomousProfessional" },
                    { new Guid("c4000001-0000-4000-8000-000000000002"), 0, "Kiwify", 1, 2, "kiwify-plan-golden", 0, "AutonomousProfessional" },
                    { new Guid("c4000001-0000-4000-8000-000000000003"), 5, "Kiwify", 1, 3, "kiwify-plan-empresa", 0, "ClinicAdmin" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutAuditEvents_ExternalOrderId_ReceivedAtUtc",
                table: "CheckoutAuditEvents",
                columns: new[] { "ExternalOrderId", "ReceivedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutAuditEvents_ReceivedAtUtc",
                table: "CheckoutAuditEvents",
                column: "ReceivedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutProductPlanMap_Gateway_ProductId",
                table: "CheckoutProductPlanMap",
                columns: new[] { "Gateway", "ProductId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessedCheckoutEvents_Gateway_ExternalOrderId_EventType",
                table: "ProcessedCheckoutEvents",
                columns: new[] { "Gateway", "ExternalOrderId", "EventType" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CheckoutAuditEvents");

            migrationBuilder.DropTable(
                name: "CheckoutProductPlanMap");

            migrationBuilder.DropTable(
                name: "ProcessedCheckoutEvents");
        }
    }
}
