using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace dotnetApp.Migrations
{
    /// <inheritdoc />
    public partial class AddFundamentalsLeverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DebtToEquity",
                table: "CseFinancialReports",
                type: "decimal(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeverageEntity",
                table: "CseFinancialReports",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "LeverageStatus",
                table: "CseFinancialReports",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "LiabilitiesToEquity",
                table: "CseFinancialReports",
                type: "decimal(18,4)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DebtToEquity",
                table: "CseFinancialReports");

            migrationBuilder.DropColumn(
                name: "LeverageEntity",
                table: "CseFinancialReports");

            migrationBuilder.DropColumn(
                name: "LeverageStatus",
                table: "CseFinancialReports");

            migrationBuilder.DropColumn(
                name: "LiabilitiesToEquity",
                table: "CseFinancialReports");
        }
    }
}
