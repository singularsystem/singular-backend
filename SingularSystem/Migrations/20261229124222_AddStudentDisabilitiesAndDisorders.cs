using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class AddStudentDisabilitiesAndDisorders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Student_TypeOfDisabilities",
                columns: table => new
                {
                    ID = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StudentID = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Disability = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Student_TypeOfDisabilities", x => x.ID);
                    table.ForeignKey(
                        name: "FK_Student_TypeOfDisabilities_Students_StudentID",
                        column: x => x.StudentID,
                        principalTable: "Students",
                        principalColumn: "ID",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Student_TypeOfDisorders",
                columns: table => new
                {
                    ID = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StudentID = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Disorder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Student_TypeOfDisorders", x => x.ID);
                    table.ForeignKey(
                        name: "FK_Student_TypeOfDisorders_Students_StudentID",
                        column: x => x.StudentID,
                        principalTable: "Students",
                        principalColumn: "ID",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Student_TypeOfDisabilities_StudentID_Disability",
                table: "Student_TypeOfDisabilities",
                columns: new[] { "StudentID", "Disability" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Student_TypeOfDisorders_StudentID_Disorder",
                table: "Student_TypeOfDisorders",
                columns: new[] { "StudentID", "Disorder" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Student_TypeOfDisabilities");

            migrationBuilder.DropTable(
                name: "Student_TypeOfDisorders");
        }
    }
}
