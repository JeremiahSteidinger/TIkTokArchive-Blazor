using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TikTokArchive.Entities.Migrations
{
    /// <inheritdoc />
    public partial class AddDuplicateDetection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "Videos",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<double>(
                name: "DurationSeconds",
                table: "Videos",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HashErrorMessage",
                table: "Videos",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<DateTime>(
                name: "HashedAt",
                table: "Videos",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PerceptualHash",
                table: "Videos",
                type: "varchar(1024)",
                maxLength: 1024,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "DuplicateDismissals",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    VideoIdA = table.Column<int>(type: "int", nullable: false),
                    VideoIdB = table.Column<int>(type: "int", nullable: false),
                    DismissedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DuplicateDismissals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DuplicateDismissals_Videos_VideoIdA",
                        column: x => x.VideoIdA,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DuplicateDismissals_Videos_VideoIdB",
                        column: x => x.VideoIdB,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_Videos_ContentHash",
                table: "Videos",
                column: "ContentHash");

            migrationBuilder.CreateIndex(
                name: "IX_Videos_HashedAt",
                table: "Videos",
                column: "HashedAt");

            migrationBuilder.CreateIndex(
                name: "IX_DuplicateDismissals_VideoIdA_VideoIdB",
                table: "DuplicateDismissals",
                columns: new[] { "VideoIdA", "VideoIdB" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DuplicateDismissals_VideoIdB",
                table: "DuplicateDismissals",
                column: "VideoIdB");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DuplicateDismissals");

            migrationBuilder.DropIndex(
                name: "IX_Videos_ContentHash",
                table: "Videos");

            migrationBuilder.DropIndex(
                name: "IX_Videos_HashedAt",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "HashErrorMessage",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "HashedAt",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "PerceptualHash",
                table: "Videos");
        }
    }
}
