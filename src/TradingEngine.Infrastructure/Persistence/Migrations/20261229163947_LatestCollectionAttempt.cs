using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TradingEngine.Infrastructure.Persistence.Migrations;

public partial class _20261229163947_LatestCollectionAttempt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_PriceCollectionAttempts_Instrument_Latest",
            table: "PriceCollectionAttempts",
            columns: new[] { "WatchedInstrumentId", "RecordedAt", "ScheduledFor", "Id" },
            descending: new[] { false, true, true, true });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_PriceCollectionAttempts_Instrument_Latest",
            table: "PriceCollectionAttempts");
    }
}
