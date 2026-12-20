-- ============================================================================
-- Demonstration of the client.fn_client_daily_payments function.
-- Runs automatically during container initialization.
-- ============================================================================

\echo ''
\echo '=== Demo: Client 1, interval 2022-01-02 .. 2022-01-07 ==='
SELECT * FROM client.fn_client_daily_payments(1, DATE '2022-01-02', DATE '2022-01-07');

\echo ''
\echo '=== Demo: Client 2, interval 2022-01-04 .. 2022-01-11 ==='
SELECT * FROM client.fn_client_daily_payments(2, DATE '2022-01-04', DATE '2022-01-11');