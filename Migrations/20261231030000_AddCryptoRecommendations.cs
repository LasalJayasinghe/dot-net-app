using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace dotnetApp.Migrations
{
    /// <inheritdoc />
    public partial class AddCryptoRecommendations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CryptoRecommendationRuns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    CandleDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CoinsLiquid = table.Column<int>(type: "int", nullable: false),
                    CoinsScanned = table.Column<int>(type: "int", nullable: false),
                    Graded = table.Column<int>(type: "int", nullable: false),
                    Notes = table.Column<string>(type: "text", nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    PicksCreated = table.Column<int>(type: "int", nullable: false),
                    RanAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    RuleVersion = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CryptoRecommendationRuns", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "CryptoRecommendations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    BaseAsset = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    BeatBtc = table.Column<bool>(type: "tinyint(1)", nullable: true),
                    BtcAtClose = table.Column<decimal>(type: "decimal(28,10)", nullable: true),
                    BtcAtCreate = table.Column<decimal>(type: "decimal(28,10)", nullable: true),
                    BtcAtEntry = table.Column<decimal>(type: "decimal(28,10)", nullable: true),
                    BtcReturnPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    BuyBy = table.Column<DateOnly>(type: "date", nullable: false),
                    BuyPrice = table.Column<decimal>(type: "decimal(28,10)", nullable: false),
                    CandleDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CloseReason = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ClosedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Confidence = table.Column<string>(type: "varchar(10)", maxLength: 10, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    EnteredOn = table.Column<DateOnly>(type: "date", nullable: true),
                    EntryPrice = table.Column<decimal>(type: "decimal(28,10)", nullable: true),
                    ExitPrice = table.Column<decimal>(type: "decimal(28,10)", nullable: true),
                    HoldUntil = table.Column<DateOnly>(type: "date", nullable: true),
                    MedianQuoteVolume = table.Column<decimal>(type: "decimal(20,2)", nullable: false),
                    NetGainAtTargetPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: false),
                    NetLossAtStopPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: false),
                    NetReturnPercent = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    PriceAtCreate = table.Column<decimal>(type: "decimal(28,10)", nullable: false),
                    ReasonsJson = table.Column<string>(type: "text", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    RuleVersion = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Score = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    StopLoss = table.Column<decimal>(type: "decimal(28,10)", nullable: false),
                    Symbol = table.Column<string>(type: "varchar(30)", maxLength: 30, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    TargetPrice = table.Column<decimal>(type: "decimal(28,10)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CryptoRecommendations", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_CryptoRecommendationRuns_CandleDate",
                table: "CryptoRecommendationRuns",
                column: "CandleDate",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CryptoRecommendations_CandleDate_Symbol",
                table: "CryptoRecommendations",
                columns: new[] { "CandleDate", "Symbol" });

            migrationBuilder.CreateIndex(
                name: "IX_CryptoRecommendations_Status",
                table: "CryptoRecommendations",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_CryptoRecommendations_Symbol",
                table: "CryptoRecommendations",
                column: "Symbol");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CryptoRecommendationRuns");

            migrationBuilder.DropTable(
                name: "CryptoRecommendations");
        }
    }
}
