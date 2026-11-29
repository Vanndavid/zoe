using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommitmentSuggestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CommitmentSuggestions",
                columns: table => new
                {
                    CommitmentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Suggestion = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    IfThen = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommitmentSuggestions", x => x.CommitmentId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CommitmentSuggestions");
        }
    }
}
