using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWeeklyReviewSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WeeklyReviewDay",
                table: "UserSettings",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Sunday");

            migrationBuilder.AddColumn<bool>(
                name: "WeeklyReviewEnabled",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "WeeklyReviewTime",
                table: "UserSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 612000000000L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WeeklyReviewDay",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "WeeklyReviewEnabled",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "WeeklyReviewTime",
                table: "UserSettings");
        }
    }
}
