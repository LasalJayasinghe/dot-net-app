using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace dotnetApp.Migrations
{
    /// <inheritdoc />
    public partial class AddStockRecommendations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Sector",
                table: "CseSecurities",
                type: "varchar(100)",
                maxLength: 100,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "RecommendationRuns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PicksCreated = table.Column<int>(type: "int", nullable: false),
                    ReviewsCreated = table.Column<int>(type: "int", nullable: false),
                    Graded = table.Column<int>(type: "int", nullable: false),
                    RuleVersion = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Notes = table.Column<string>(type: "text", nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    RanAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecommendationRuns", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "StockRecommendations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Kind = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Symbol = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    UserId = table.Column<string>(type: "varchar(255)", maxLength: 255, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Verdict = table.Column<string>(type: "varchar(10)", maxLength: 10, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Sector = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    PriceAtCreate = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    BuyPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    TargetPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    StopLoss = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    NetGainAtTargetPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    NetLossAtStopPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    BuyBy = table.Column<DateOnly>(type: "date", nullable: true),
                    HoldUntil = table.Column<DateOnly>(type: "date", nullable: true),
                    Score = table.Column<int>(type: "int", nullable: false),
                    Confidence = table.Column<string>(type: "varchar(10)", maxLength: 10, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ReasonsJson = table.Column<string>(type: "text", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    RuleVersion = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    DividendPerShareAtCreate = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    AspiAtCreate = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    EnteredOn = table.Column<DateOnly>(type: "date", nullable: true),
                    EntryPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    AspiAtEntry = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    ClosedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    ExitPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    AspiAtClose = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    CloseReason = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    DividendsReceived = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    NetReturnPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    AspiReturnPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    BeatAspi = table.Column<bool>(type: "tinyint(1)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockRecommendations", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_RecommendationRuns_SessionDate",
                table: "RecommendationRuns",
                column: "SessionDate",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockRecommendations_SessionDate_Kind",
                table: "StockRecommendations",
                columns: new[] { "SessionDate", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_StockRecommendations_Status_Kind",
                table: "StockRecommendations",
                columns: new[] { "Status", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_StockRecommendations_Symbol",
                table: "StockRecommendations",
                column: "Symbol");

            migrationBuilder.CreateIndex(
                name: "IX_StockRecommendations_UserId_SessionDate",
                table: "StockRecommendations",
                columns: new[] { "UserId", "SessionDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecommendationRuns");

            migrationBuilder.DropTable(
                name: "StockRecommendations");

            migrationBuilder.DropColumn(
                name: "Sector",
                table: "CseSecurities");
        }
    }
}
