using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Zoe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMonthlyBudget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MonthlyBudgetUsd",
                table: "UserSettings",
                type: "TEXT",
                nullable: false,
                defaultValue: 15m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MonthlyBudgetUsd",
                table: "UserSettings");
        }
    }
}
