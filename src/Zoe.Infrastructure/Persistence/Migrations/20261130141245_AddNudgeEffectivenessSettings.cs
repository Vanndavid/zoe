using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNudgeEffectivenessSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "NudgeBaselineRate",
                table: "UserSettings",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "NudgeBaselineWeek",
                table: "UserSettings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NudgeThresholdOffset",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NudgeBaselineRate",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "NudgeBaselineWeek",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "NudgeThresholdOffset",
                table: "UserSettings");
        }
    }
}
