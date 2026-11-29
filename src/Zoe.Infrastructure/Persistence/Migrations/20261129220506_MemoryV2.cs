using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MemoryV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Summary",
                table: "Memories",
                newName: "Statement");

            migrationBuilder.AddColumn<double>(
                name: "Confidence",
                table: "Memories",
                type: "REAL",
                nullable: false,
                defaultValue: 0.5);

            migrationBuilder.AddColumn<string>(
                name: "Evidence",
                table: "Memories",
                type: "TEXT",
                nullable: false,
                defaultValueSql: "'[]'");

            migrationBuilder.AddColumn<bool>(
                name: "IsUserEdited",
                table: "Memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "LastConfirmedAt",
                table: "Memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.Sql(
                """
                UPDATE "Memories"
                SET "Confidence" = CASE
                        WHEN "RelevanceScore" > 0.0 AND "RelevanceScore" <= 1.0 THEN "RelevanceScore"
                        WHEN "RelevanceScore" > 1.0 THEN 1.0
                        ELSE 0.5
                    END,
                    "LastConfirmedAt" = "CreatedAt"
                WHERE "LastConfirmedAt" = 0;
                """);

            migrationBuilder.DropIndex(
                name: "IX_Memories_RelevanceScore",
                table: "Memories");

            migrationBuilder.DropColumn(
                name: "RelevanceScore",
                table: "Memories");

            migrationBuilder.CreateTable(
                name: "MemoryTombstones",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    StatementHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DeletedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MemoryTombstones", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemoryTombstones_StatementHash",
                table: "MemoryTombstones",
                column: "StatementHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MemoryTombstones");

            migrationBuilder.DropColumn(
                name: "Confidence",
                table: "Memories");

            migrationBuilder.DropColumn(
                name: "Evidence",
                table: "Memories");

            migrationBuilder.DropColumn(
                name: "IsUserEdited",
                table: "Memories");

            migrationBuilder.DropColumn(
                name: "LastConfirmedAt",
                table: "Memories");

            migrationBuilder.RenameColumn(
                name: "Statement",
                table: "Memories",
                newName: "Summary");

            migrationBuilder.AddColumn<double>(
                name: "RelevanceScore",
                table: "Memories",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.CreateIndex(
                name: "IX_Memories_RelevanceScore",
                table: "Memories",
                column: "RelevanceScore");
        }
    }
}
