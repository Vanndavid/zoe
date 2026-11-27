using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ExtendGoals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Horizon",
                table: "Goals",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "Quarter");

            migrationBuilder.AddColumn<string>(
                name: "LifeArea",
                table: "Goals",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "Other");

            migrationBuilder.AddColumn<double>(
                name: "WeeklyHoursTarget",
                table: "Goals",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Why",
                table: "Goals",
                type: "TEXT",
                maxLength: 2000,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Horizon",
                table: "Goals");

            migrationBuilder.DropColumn(
                name: "LifeArea",
                table: "Goals");

            migrationBuilder.DropColumn(
                name: "WeeklyHoursTarget",
                table: "Goals");

            migrationBuilder.DropColumn(
                name: "Why",
                table: "Goals");
        }
    }
}
