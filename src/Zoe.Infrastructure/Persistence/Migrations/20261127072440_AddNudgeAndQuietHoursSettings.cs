using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNudgeAndQuietHoursSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxInterventionsPerHour",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 3);

            migrationBuilder.AddColumn<long>(
                name: "QuietHoursEnd",
                table: "UserSettings",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "QuietHoursStart",
                table: "UserSettings",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxInterventionsPerHour",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "QuietHoursEnd",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "QuietHoursStart",
                table: "UserSettings");
        }
    }
}
