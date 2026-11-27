using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrivacy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OutboundLog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    At = table.Column<long>(type: "INTEGER", nullable: false),
                    Job = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    StablePrefix = table.Column<string>(type: "TEXT", nullable: false),
                    Prompt = table.Column<string>(type: "TEXT", nullable: false),
                    ResponseText = table.Column<string>(type: "TEXT", nullable: true),
                    InputTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    OutputTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CacheReadTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CacheWriteTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CostUsd = table.Column<decimal>(type: "TEXT", nullable: true),
                    IsFallback = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutboundLog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PrivacyRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Pattern = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrivacyRules", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "PrivacyRules",
                columns: new[] { "Id", "CreatedAt", "Kind", "Pattern" },
                values: new object[,]
                {
                    { new Guid("11111111-1111-1111-1111-111111111101"), 639028224000000000L, "App", "1Password" },
                    { new Guid("11111111-1111-1111-1111-111111111102"), 639028224000000000L, "App", "KeePass" },
                    { new Guid("11111111-1111-1111-1111-111111111103"), 639028224000000000L, "App", "KeePassXC" },
                    { new Guid("11111111-1111-1111-1111-111111111104"), 639028224000000000L, "App", "Bitwarden" },
                    { new Guid("11111111-1111-1111-1111-111111111105"), 639028224000000000L, "TitleContains", "InPrivate" },
                    { new Guid("11111111-1111-1111-1111-111111111106"), 639028224000000000L, "TitleContains", "Incognito" },
                    { new Guid("11111111-1111-1111-1111-111111111107"), 639028224000000000L, "TitleContains", "Private Browsing" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_OutboundLog_At",
                table: "OutboundLog",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_PrivacyRules_Kind_Pattern",
                table: "PrivacyRules",
                columns: new[] { "Kind", "Pattern" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OutboundLog");

            migrationBuilder.DropTable(
                name: "PrivacyRules");
        }
    }
}
