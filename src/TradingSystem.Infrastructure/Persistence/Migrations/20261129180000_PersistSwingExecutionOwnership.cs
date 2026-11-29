using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TradingSystem.Infrastructure.Persistence.Migrations;

[DbContext(typeof(TradingDbContext))]
[Migration("20261129180000_PersistSwingExecutionOwnership")]
public sealed class PersistSwingExecutionOwnership : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "IsSwing", schema: "trading", table: "live_execution_intents",
            type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<string>(name: "RenewedProtectionReference", schema: "trading", table: "live_execution_intents",
            type: "character varying(20)", maxLength: 20, nullable: true);
        migrationBuilder.AddColumn<string>(name: "SwingExitReference", schema: "trading", table: "live_execution_intents",
            type: "character varying(20)", maxLength: 20, nullable: true);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "IsSwing", schema: "trading", table: "live_execution_intents");
        migrationBuilder.DropColumn(name: "RenewedProtectionReference", schema: "trading", table: "live_execution_intents");
        migrationBuilder.DropColumn(name: "SwingExitReference", schema: "trading", table: "live_execution_intents");
    }
}
