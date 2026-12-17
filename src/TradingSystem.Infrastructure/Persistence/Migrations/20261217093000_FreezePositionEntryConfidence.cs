using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TradingSystem.Infrastructure.Persistence.Migrations;

[DbContext(typeof(TradingDbContext))]
[Migration("20261217093000_FreezePositionEntryConfidence")]
public sealed class FreezePositionEntryConfidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "EntryConfidenceJson", schema: "trading",
            table: "market_paper_positions", type: "jsonb", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "EntryConfidenceJson", schema: "trading", table: "market_paper_positions");
}
