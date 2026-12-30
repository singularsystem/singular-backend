using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class ScopeStudentDocumentIndexesByTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Students_CPF",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_RG",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_SUSCard",
                table: "Students");

            migrationBuilder.AlterColumn<string>(
                name: "TenantId",
                table: "Students",
                type: "nvarchar(450)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Students_CPF_Public",
                table: "Students",
                column: "CPF",
                unique: true,
                filter: "[TenantId] IS NULL AND [CPF] IS NOT NULL AND [CPF] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_RG_Public",
                table: "Students",
                column: "RG",
                unique: true,
                filter: "[TenantId] IS NULL AND [RG] IS NOT NULL AND [RG] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_SUSCard_Public",
                table: "Students",
                column: "SUSCard",
                unique: true,
                filter: "[TenantId] IS NULL AND [SUSCard] IS NOT NULL AND [SUSCard] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_TenantId_CPF_Private",
                table: "Students",
                columns: new[] { "TenantId", "CPF" },
                unique: true,
                filter: "[TenantId] IS NOT NULL AND [CPF] IS NOT NULL AND [CPF] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_TenantId_RG_Private",
                table: "Students",
                columns: new[] { "TenantId", "RG" },
                unique: true,
                filter: "[TenantId] IS NOT NULL AND [RG] IS NOT NULL AND [RG] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_TenantId_SUSCard_Private",
                table: "Students",
                columns: new[] { "TenantId", "SUSCard" },
                unique: true,
                filter: "[TenantId] IS NOT NULL AND [SUSCard] IS NOT NULL AND [SUSCard] <> '' AND [IsActive] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Students_CPF_Public",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_RG_Public",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_SUSCard_Public",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_TenantId_CPF_Private",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_TenantId_RG_Private",
                table: "Students");

            migrationBuilder.DropIndex(
                name: "IX_Students_TenantId_SUSCard_Private",
                table: "Students");

            migrationBuilder.AlterColumn<string>(
                name: "TenantId",
                table: "Students",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Students_CPF",
                table: "Students",
                column: "CPF",
                unique: true,
                filter: "[CPF] IS NOT NULL AND [CPF] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_RG",
                table: "Students",
                column: "RG",
                unique: true,
                filter: "[RG] IS NOT NULL AND [RG] <> '' AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Students_SUSCard",
                table: "Students",
                column: "SUSCard",
                unique: true,
                filter: "[SUSCard] IS NOT NULL AND [SUSCard] <> '' AND [IsActive] = 1");
        }
    }
}
