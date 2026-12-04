using Npgsql;
using System.Globalization;
using System.Text.Json;

// Bounded, offline-operator export. No host services, broker clients or database writes.
// Preserve the selected provider, rather than using display-fallback chart candles.
try
{
    if (args.Length != 3 || !DateOnly.TryParseExact(args[0], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) || args[1] is not ("Groww" or "Upstox" or "Observed"))
        throw new ArgumentException("Use <yyyy-MM-dd> Groww|Upstox|Observed <new-output-file>.");
    if (File.Exists(args[2])) throw new IOException("Output already exists.");
    var connection = Environment.GetEnvironmentVariable("REPLAY_EXPORT_DATABASE")
        ?? Environment.GetEnvironmentVariable("ConnectionStrings__TradingDatabase")
        ?? Environment.GetEnvironmentVariable("APPSETTING_ConnectionStrings__TradingDatabase")
        ?? Environment.GetEnvironmentVariable("POSTGRESQLCONNSTR_TradingDatabase")
        ?? throw new InvalidOperationException("Database configuration unavailable.");
    var config = new NpgsqlConnectionStringBuilder(connection)
        { Timeout = 10, CommandTimeout = 30, ApplicationName = "ReadOnlyReplayInputExport", Pooling = false };
    await using var db = new NpgsqlConnection(config.ConnectionString);
    await db.OpenAsync();
    await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    await using (var guard = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout='25s'; SET LOCAL lock_timeout='2s';", db, tx))
        await guard.ExecuteNonQueryAsync();
    var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5.5)).ToUniversalTime();
    if (args[1] == "Observed")
    {
        await using var journalFile = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(journalFile);
        var count = 0;
        long bytes = 0;
        // Exact indexed stream keys + bounded keyset pages avoid sorting the
        // entire expanded day under one statement timeout. Keep the same
        // repeatable-read, read-only snapshot across all pages/markets.
        foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
        {
            var marketCount = 0;
            foreach (var engine in new[] { "regular", "positions", "market-data" })
            {
                var cursorAt = start;
                var cursorId = Guid.Empty;
                while (true)
                {
                    await using var query = new NpgsqlCommand("""
                        SELECT "Id", "OccurredAtUtc", "DetailsJson" FROM trading.system_events
                        WHERE "EventType"=@type AND "OccurredAtUtc">=@start AND "OccurredAtUtc"<@end
                          AND ("OccurredAtUtc", "Id") > (@cursorAt, @cursorId)
                        ORDER BY "OccurredAtUtc", "Id" LIMIT 1000
                        """, db, tx);
                    query.Parameters.AddWithValue("type", $"ReplayInput.{market}.{engine}");
                    query.Parameters.AddWithValue("start", start);
                    query.Parameters.AddWithValue("end", start.AddDays(1));
                    query.Parameters.AddWithValue("cursorAt", cursorAt);
                    query.Parameters.AddWithValue("cursorId", cursorId);
                    await using var rows = await query.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
                    var pageCount = 0;
                    while (await rows.ReadAsync())
                    {
                        cursorId = rows.GetGuid(0);
                        cursorAt = rows.GetFieldValue<DateTimeOffset>(1);
                        var line = rows.GetString(2);
                        var lineBytes = System.Text.Encoding.UTF8.GetByteCount(line);
                        if (++marketCount > 500000 || lineBytes > 8 * 1024 * 1024 ||
                            (bytes += lineBytes + 1L) > 8L * 1024 * 1024 * 1024)
                            throw new InvalidDataException("Observed journal export bound reached; output is not complete.");
                        await writer.WriteLineAsync(line);
                        pageCount++; count++;
                    }
                    if (pageCount < 1000) break;
                }
            }
            Console.WriteLine($"Observed {market}: {marketCount} frames, keyset pages of at most 1000.");
        }
        Console.WriteLine($"Observed replay journal: {count} frames; bounded read-only export.");
        return;
    }
    var output = new Dictionary<string, object>();
    foreach (var (market, symbol) in new[] { ("nifty", "NIFTY"), ("bank-nifty", "BANKNIFTY"), ("sensex", "SENSEX") })
    {
        const string sql = """
            WITH selected AS (
              SELECT "Id", "TradingSymbol", "Type" FROM trading.instruments
              WHERE "TradingSymbol"=@symbol AND "Type"=1
              UNION ALL
              (SELECT "Id", "TradingSymbol", "Type" FROM trading.instruments
               WHERE "TradingSymbol" LIKE @prefix AND "Type"=2 AND "ExpiryDate">=@date
               ORDER BY "ExpiryDate", "TradingSymbol" LIMIT 1)
            )
            SELECT i."TradingSymbol",i."Type",c."OpenTimeUtc",c."Open",c."High",c."Low",c."Close",c."Volume"
            FROM selected i JOIN trading.candles c ON c."InstrumentId"=i."Id"
            WHERE c."Source"=@source AND c."IntervalSeconds"=60
              AND c."OpenTimeUtc">=@start AND c."OpenTimeUtc"<@end
              AND (c."OpenTimeUtc" AT TIME ZONE 'Asia/Kolkata')::time >= time '09:15'
              AND (c."OpenTimeUtc" AT TIME ZONE 'Asia/Kolkata')::time < time '15:30'
            ORDER BY c."OpenTimeUtc", i."TradingSymbol"
            """;
        await using var command = new NpgsqlCommand(sql, db, tx);
        command.Parameters.AddWithValue("symbol", symbol);
        command.Parameters.AddWithValue("prefix", symbol + "%");
        command.Parameters.AddWithValue("date", day);
        command.Parameters.AddWithValue("source", args[1]);
        command.Parameters.AddWithValue("start", start.AddDays(-7));
        command.Parameters.AddWithValue("end", start.AddDays(1));
        var candles = new List<object>(); var volume = new List<object>();
        string? future = null;
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc));
            if (rows.GetInt32(1) == 1)
                candles.Add(new { openTimeUtc = at, intervalSeconds = 60, open = rows.GetDecimal(3),
                    high = rows.GetDecimal(4), low = rows.GetDecimal(5), close = rows.GetDecimal(6), volume = rows.GetInt64(7), isClosed = true });
            else
            {
                future = rows.GetString(0);
                volume.Add(new { openTimeUtc = at, volume = rows.GetInt64(7), isClosed = true });
            }
        }
        output[market] = new { candles, futuresVolume = volume, source = args[1], confirmationFuture = future };
        Console.WriteLine($"{market}: {candles.Count} candles, {volume.Count} recorded future-volume bars.");
    }
    // Keep the exact recorded admission receipts beside the candles. This avoids
    // substituting a dashboard's bounded/latest decision list for earlier entries.
    var audits = new List<object>();
    await using (var command = new NpgsqlCommand("""
        SELECT "Market", "CandleTimeUtc", "Outcome", "Confidence", "ReasonsJson"
        FROM trading.market_strategy_audits
        WHERE "CandleTimeUtc">=@start AND "CandleTimeUtc"<@end
          AND "Market" IN ('nifty','bank-nifty','sensex')
          AND "Outcome"='PaperPositionOpened'
        ORDER BY "CandleTimeUtc", "Id" LIMIT 1000
        """, db, tx))
    {
        command.Parameters.AddWithValue("start", start);
        command.Parameters.AddWithValue("end", start.AddDays(1));
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
            audits.Add(new { market = rows.GetString(0), candleTimeUtc = rows.GetDateTime(1),
                outcome = rows.GetString(2), confidence = rows.GetDecimal(3),
                evidence = JsonDocument.Parse(rows.GetString(4)).RootElement.Clone() });
        if (audits.Count == 1000) throw new InvalidDataException("Entry audit export bound reached.");
    }
    output["entryAudits"] = audits;
    // Persisted decision vectors and execution samples are a separate parity
    // source: current/final candle rows cannot prove what an earlier cycle saw.
    foreach (var (name, sql, bound) in new[]
    {
        ("niftyDecisionReceipts", """
            SELECT row_to_json(e)::text FROM trading.strategy_evaluations e
            JOIN trading.instruments i ON i."Id"=e."InstrumentId"
            WHERE i."TradingSymbol"='NIFTY' AND i."Type"=1
              AND e."CandleTimeUtc">=@start AND e."CandleTimeUtc"<@end
            ORDER BY e."CandleTimeUtc",e."RecordedAtUtc",e."Id" LIMIT 5000
            """, 5000),
        ("niftyTradeReceipts", """
            SELECT row_to_json(p)::text FROM trading.paper_trade_results p
            JOIN trading.signals s ON s."Id"=p."SignalId"
            JOIN trading.instruments i ON i."Id"=s."InstrumentId"
            WHERE i."TradingSymbol"='NIFTY' AND i."Type"=1
              AND s."MarketDataTimestampUtc">=@start AND s."MarketDataTimestampUtc"<@end
            ORDER BY p."ClosedAtUtc",p."Id" LIMIT 1000
            """, 1000),
        ("niftyPriceSamples", """
            SELECT row_to_json(p)::text FROM trading.paper_trade_price_samples p
            JOIN trading.signals s ON s."Id"=p."SignalId"
            JOIN trading.instruments i ON i."Id"=s."InstrumentId"
            WHERE i."TradingSymbol"='NIFTY' AND i."Type"=1
              AND s."MarketDataTimestampUtc">=@start AND s."MarketDataTimestampUtc"<@end
            ORDER BY p."ObservedAtUtc",p."Id" LIMIT 20000
            """, 20000)
    })
    {
        var receipts = new List<JsonElement>();
        await using var query = new NpgsqlCommand(sql, db, tx);
        query.Parameters.AddWithValue("start", start);
        query.Parameters.AddWithValue("end", start.AddDays(1));
        await using var rows = await query.ExecuteReaderAsync();
        while (await rows.ReadAsync())
            receipts.Add(JsonDocument.Parse(rows.GetString(0)).RootElement.Clone());
        if (receipts.Count == bound) throw new InvalidDataException("Parity receipt export bound reached.");
        output[name] = receipts;
        Console.WriteLine($"{name}: {receipts.Count} recorded rows.");
    }
    output["provenance"] = new { version = "readonly-replay-input-export-v1", tradingDate = day,
        source = args[1], exportedAtUtc = DateTimeOffset.UtcNow, readOnly = true };
    await using var file = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None);
    await JsonSerializer.SerializeAsync(file, output);
}
catch (Exception e)
{
    Console.Error.WriteLine("Replay input export failed: " + e.GetType().Name + " / " + e.InnerException?.GetType().Name +
        (e is PostgresException pg ? " / " + pg.SqlState : ""));
    Environment.ExitCode = 1;
}
