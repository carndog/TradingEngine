using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TradingEngine.Infrastructure.Persistence.Migrations;

public partial class UniqueActiveInstrumentListing : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            IF EXISTS (
                SELECT 1 FROM WatchedInstruments WITH (TABLOCKX, HOLDLOCK)
                WHERE DeletedAt IS NULL
                GROUP BY UPPER(LTRIM(RTRIM(Exchange))), UPPER(LTRIM(RTRIM(Symbol)))
                HAVING COUNT(*) > 1)
                THROW 51000, 'Duplicate active instrument listings prevent migration. Run the listing-uniqueness diagnostic and obtain an approved remediation plan; no records have been changed.', 1;
            """);

        migrationBuilder.DropIndex(
            name: "UX_WatchedInstruments_Exchange_Symbol_QuoteCurrency",
            table: "WatchedInstruments");

        migrationBuilder.CreateIndex(
            name: "UX_WatchedInstruments_Exchange_Symbol",
            table: "WatchedInstruments",
            columns: new[] { "Exchange", "Symbol" },
            unique: true,
            filter: "[DeletedAt] IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "UX_WatchedInstruments_Exchange_Symbol",
            table: "WatchedInstruments");

        migrationBuilder.CreateIndex(
            name: "UX_WatchedInstruments_Exchange_Symbol_QuoteCurrency",
            table: "WatchedInstruments",
            columns: new[] { "Exchange", "Symbol", "QuoteCurrency" },
            unique: true,
            filter: "[DeletedAt] IS NULL");
    }
}
