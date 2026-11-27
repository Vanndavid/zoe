using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckInSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CheckInDays",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 31);

            migrationBuilder.AddColumn<bool>(
                name: "CheckInsEnabled",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "EveningCheckInTime",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 648000000000L);

            migrationBuilder.AddColumn<long>(
                name: "MorningCheckInTime",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 324000000000L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CheckInDays",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "CheckInsEnabled",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "EveningCheckInTime",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "MorningCheckInTime",
                table: "UserSettings");
        }
    }
}
