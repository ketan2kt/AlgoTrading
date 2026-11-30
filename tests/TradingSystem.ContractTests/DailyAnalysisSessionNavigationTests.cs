using Microsoft.EntityFrameworkCore;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.ContractTests;

public sealed class DailyAnalysisSessionNavigationTests
{
    [Fact]
    public void SessionCatalogTranslatesToBoundedServerSideDatesWithoutLoadingReports()
    {
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused").Options, TimeProvider.System);
        var start = new DateTimeOffset(2026, 10, 25, 18, 30, 0, TimeSpan.Zero);
        var end = start.AddDays(31);
        var sql = EfDailyTradingDiagnosticsReader.SessionDatesQuery(db, start, end).OrderBy(d => d).ToQueryString();
        Assert.Contains("UNION", sql, StringComparison.Ordinal);
        Assert.Contains("AT TIME ZONE 'UTC'", sql, StringComparison.Ordinal);
        Assert.Contains("330", sql, StringComparison.Ordinal);
        Assert.True(sql.Contains("::date", StringComparison.Ordinal) || sql.Contains(" AS date)", StringComparison.Ordinal), sql);
        Assert.Contains("ORDER BY", sql, StringComparison.Ordinal);
        Assert.Contains(db.Model.FindEntityType(typeof(Candle))!.GetTableName()!, sql, StringComparison.Ordinal);
        Assert.Contains(db.Model.FindEntityType(typeof(PaperTradeResult))!.GetTableName()!, sql, StringComparison.Ordinal);
        Assert.Contains(db.Model.FindEntityType(typeof(MarketPaperPosition))!.GetTableName()!, sql, StringComparison.Ordinal);
        Assert.Contains(">=", sql, StringComparison.Ordinal);
        Assert.Contains("<", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("HistoricalQuote", sql, StringComparison.Ordinal);
    }
}
