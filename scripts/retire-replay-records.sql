-- Single bounded batch. Defaults to read-only. Connect to the Sarthico DB only.
-- After the verified website rollout and capture shutdown, pass
-- -v retirement_confirmed=on to psql and repeat until every remaining count is zero.
-- Missing tables, active locks or an unexpected database abort the transaction.
\set ON_ERROR_STOP on
\if :{?retirement_confirmed}
\else
\set retirement_confirmed off
\endif
BEGIN;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '90s';
\if :retirement_confirmed
DO $guard$
BEGIN
    IF current_database() NOT IN ('trading_system','sarthico_retirement_test') THEN
        RAISE EXCEPTION 'Not the expected trading database';
    END IF;
    IF current_database() = 'trading_system'
       AND (clock_timestamp() AT TIME ZONE 'Asia/Kolkata')::time BETWEEN time '09:00' AND time '15:45' THEN
        RAISE EXCEPTION 'Refusing to run during the trading or capture window';
    END IF;
    IF NOT pg_try_advisory_xact_lock(827406131::bigint) THEN
        RAISE EXCEPTION 'A retirement batch is already running';
    END IF;
END $guard$;
\else
SET TRANSACTION READ ONLY;
\endif
-- Exact persisted keys; do not rely on a broad prefix or delete normal engine evidence.
\set event_match '"EventType" IN (''OperationalAutomation.ReplayInputAudit'',''ReplayInput.nifty.regular'',''ReplayInput.nifty.positions'',''ReplayInput.nifty.market-data'',''ReplayInput.sensex.regular'',''ReplayInput.sensex.positions'',''ReplayInput.sensex.market-data'',''ReplayInput.bank-nifty.regular'',''ReplayInput.bank-nifty.positions'',''ReplayInput.bank-nifty.market-data'')'
\set audit_match '"Outcome" = ''OperationalAutomation:v1:ReplayInputAudit'' AND "Market" IN (''nifty'',''sensex'',''bank-nifty'')'
\if :retirement_confirmed
DELETE FROM trading.system_events WHERE "Id" IN
    (SELECT "Id" FROM trading.system_events WHERE :event_match LIMIT 2000);
DELETE FROM trading.market_strategy_audits WHERE "Id" IN
    (SELECT "Id" FROM trading.market_strategy_audits WHERE :audit_match LIMIT 2000);
-- These three relations contain only the retired research archive.
-- RESTRICT deliberately refuses unexpected foreign-key dependencies.
TRUNCATE TABLE ONLY trading.historical_research_candles,
               ONLY trading.historical_universe_page_receipts,
               ONLY trading.historical_instrument_master_snapshots RESTRICT;
\endif
SELECT 'replay events' AS remaining, count(*) FROM trading.system_events WHERE :event_match
UNION ALL SELECT 'replay audit rows', count(*) FROM trading.market_strategy_audits WHERE :audit_match
UNION ALL SELECT 'research candles', count(*) FROM trading.historical_research_candles
UNION ALL SELECT 'research universe pages', count(*) FROM trading.historical_universe_page_receipts
UNION ALL SELECT 'research instrument snapshots', count(*) FROM trading.historical_instrument_master_snapshots;
COMMIT;
