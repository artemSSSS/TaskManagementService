-- ============================================================================
-- Test data and checks for the client.fn_client_daily_payments function.
-- Data and expected results are taken from the Task 2 statement.
-- The script fails with an error if any check does not pass.
-- ============================================================================

-- ----------------------------------------------------------------------------
-- Test data (example from the task)
-- ----------------------------------------------------------------------------
TRUNCATE TABLE client.payments;

INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-01-03 17:24:00', 100),
(1, '2022-01-05 17:24:14', 200),
(1, '2022-01-05 18:23:34', 250),
(1, '2022-01-07 10:12:38', 50),
(2, '2022-01-05 17:24:14', 278),
(2, '2022-01-10 12:39:29', 300);

-- ----------------------------------------------------------------------------
-- Check #1: ClientId = 1, Sd = 2022-01-02, Ed = 2022-01-07
-- ----------------------------------------------------------------------------
WITH actual AS (
    SELECT * FROM client.fn_client_daily_payments(1, '2022-01-02', '2022-01-07')
),
expected(dt, total_amount) AS (
    VALUES
    ('2022-01-02'::date, 0::numeric),
    ('2022-01-03'::date, 100::numeric),
    ('2022-01-04'::date, 0::numeric),
    ('2022-01-05'::date, 450::numeric),
    ('2022-01-06'::date, 0::numeric),
    ('2022-01-07'::date, 50::numeric)
)
SELECT CASE WHEN (SELECT count(*) FROM (
            (SELECT dt, total_amount FROM actual
             EXCEPT
             SELECT dt, total_amount FROM expected)
            UNION ALL
            (SELECT dt, total_amount FROM expected
             EXCEPT
             SELECT dt, total_amount FROM actual)
        ) diffs) = 0
       THEN 'PASS' ELSE 'FAIL' END AS test_1;

-- ----------------------------------------------------------------------------
-- Check #2: ClientId = 2, Sd = 2022-01-04, Ed = 2022-01-11
-- ----------------------------------------------------------------------------
WITH actual AS (
    SELECT * FROM client.fn_client_daily_payments(2, '2022-01-04', '2022-01-11')
),
expected(dt, total_amount) AS (
    VALUES
    ('2022-01-04'::date, 0::numeric),
    ('2022-01-05'::date, 278::numeric),
    ('2022-01-06'::date, 0::numeric),
    ('2022-01-07'::date, 0::numeric),
    ('2022-01-08'::date, 0::numeric),
    ('2022-01-09'::date, 0::numeric),
    ('2022-01-10'::date, 300::numeric),
    ('2022-01-11'::date, 0::numeric)
)
SELECT CASE WHEN (SELECT count(*) FROM (
            (SELECT dt, total_amount FROM actual
             EXCEPT
             SELECT dt, total_amount FROM expected)
            UNION ALL
            (SELECT dt, total_amount FROM expected
             EXCEPT
             SELECT dt, total_amount FROM actual)
        ) diffs) = 0
       THEN 'PASS' ELSE 'FAIL' END AS test_2;

-- ----------------------------------------------------------------------------
-- Additional checks (edge cases)
-- ----------------------------------------------------------------------------

-- 3. Interval spanning several years: exactly as many non-zero rows as days with payments
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2020-01-01', '2023-12-31')
    WHERE total_amount <> 0
) = 3  -- client 1 payments: 2022-01-03 (100), 2022-01-05 (450), 2022-01-07 (50)
   THEN 'PASS' ELSE 'FAIL' END AS test_3_multi_year_nonzero_rows;

-- 4. Total row count equals the number of days in the interval (4 years)
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2020-01-01', '2023-12-31')
) = 1461  -- 2020 is a leap year: 366+365+365+365
   THEN 'PASS' ELSE 'FAIL' END AS test_4_multi_year_row_count;

-- 5. Multiple payments on the same day are summed (200 + 250 = 450)
SELECT CASE WHEN (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-01-05', '2022-01-05')
) = 450
   THEN 'PASS' ELSE 'FAIL' END AS test_5_multiple_payments_same_day;

-- 6. Client without payments — all zeros
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(999, '2022-01-01', '2022-01-03')
    WHERE total_amount <> 0
) = 0
   THEN 'PASS' ELSE 'FAIL' END AS test_6_client_without_payments;

-- 7. Swapped interval bounds — empty result (not an error)
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-01-07', '2022-01-02')
) = 0
   THEN 'PASS' ELSE 'FAIL' END AS test_7_reversed_interval;

-- ============================================================================
-- Extended tests (8-17). Each one uses its own TRUNCATE/INSERT so it does not
-- depend on the data above.
-- ============================================================================

-- 8. A payment exactly at the boundary instants is included:
--    Dt = Sd 00:00:00 and Dt = Ed 23:59:59 both belong to the interval.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-03-01 00:00:00', 10),
(1, '2022-03-03 23:59:59', 20);
SELECT CASE WHEN (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-03-01', '2022-03-03') WHERE dt = '2022-03-01'
) = 10 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-03-01', '2022-03-03') WHERE dt = '2022-03-03'
) = 20
   THEN 'PASS' ELSE 'FAIL' END AS test_8_boundary_instants; -- PASS expected

-- 9. The day right after Ed is excluded even though a payment falls on it.
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-03-01', '2022-03-03')
) = 3
   AND (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-03-01', '2022-03-03') WHERE total_amount <> 0
) = 2
   THEN 'PASS' ELSE 'FAIL' END AS test_9_day_after_ed_excluded; -- PASS expected

-- 10. A single-day interval returns exactly one row with that day's sum.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-05-15 09:00:00', 111),
(1, '2022-05-15 18:30:00', 222);
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-05-15', '2022-05-15')
) = 1 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-05-15', '2022-05-15')
) = 333
   THEN 'PASS' ELSE 'FAIL' END AS test_10_single_day_interval; -- PASS expected

-- 11. Clients are isolated from each other: client 2's payments never leak
--     into client 1's result and vice versa.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-06-10 10:00:00', 100),
(2, '2022-06-10 10:00:00', 999),
(2, '2022-06-11 10:00:00', 500);
SELECT CASE WHEN (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-06-10', '2022-06-11') WHERE dt = '2022-06-10'
) = 100 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-06-10', '2022-06-11') WHERE dt = '2022-06-11'
) = 0 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(2, '2022-06-10', '2022-06-11') WHERE dt = '2022-06-10'
) = 999 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(2, '2022-06-10', '2022-06-11') WHERE dt = '2022-06-11'
) = 500
   THEN 'PASS' ELSE 'FAIL' END AS test_11_clients_isolated; -- PASS expected

-- 12. Dates are sorted ascending and every date of the interval is present,
--     no gaps, no duplicates, no dates outside the interval.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-07-01 12:00:00', 50);
SELECT CASE WHEN (
    WITH s AS (
        SELECT dt,
               row_number() OVER (ORDER BY dt) AS rn,
               count(*)     OVER ()            AS n
        FROM client.fn_client_daily_payments(1, '2022-07-01', '2022-07-10')
    )
    SELECT count(*) FROM s
    WHERE n <> 10                     -- exactly 10 days in the interval
       OR dt <> DATE '2022-07-01' + ((rn - 1)::int * interval '1 day')::interval
) = 0
   THEN 'PASS' ELSE 'FAIL' END AS test_12_sorted_and_complete; -- PASS expected

-- 13. Cross-year interval: December, January and February days all present
--     in the correct order (the calendar generation must not break at year end).
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-12-31 23:00:00', 1000),
(1, '2023-02-01 12:00:00', 2000);
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-12-25', '2023-02-05')
) = 43
   AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-12-25', '2023-02-05') WHERE dt = '2022-12-31'
) = 1000 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-12-25', '2023-02-05') WHERE dt = '2023-02-01'
) = 2000
   THEN 'PASS' ELSE 'FAIL' END AS test_13_cross_year; -- PASS expected (Dec 7 days + Jan 31 + Feb 5 = 43)

-- 14. Leap year: February 29 exists and carries the payment of that day.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2024-02-29 15:00:00', 777);
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2024-02-28', '2024-03-01')
) = 3 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2024-02-28', '2024-03-01') WHERE dt = '2024-02-29'
) = 777
   THEN 'PASS' ELSE 'FAIL' END AS test_14_leap_day; -- PASS expected

-- 15. Negative amounts are summed correctly (refunds netted against payments).
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-08-05 10:00:00', 500),
(1, '2022-08-05 16:00:00', -200);
SELECT CASE WHEN (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-08-05', '2022-08-05')
) = 300
   THEN 'PASS' ELSE 'FAIL' END AS test_15_negative_amounts; -- PASS expected

-- 16. NULL boundaries are safe: generate_series(NULL, ...) yields 0 rows, so the
--     function returns an empty result instead of failing.
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, NULL, '2022-01-07')
) = 0 AND (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-01-02', NULL)
) = 0 AND (
    SELECT count(*) FROM client.fn_client_daily_payments(1, NULL, NULL)
) = 0
   THEN 'PASS' ELSE 'FAIL' END AS test_16_null_bounds; -- PASS expected

-- 17. Zero-amount payments do not break the sum: a day with only zero amounts
--     reports 0, and mixing a payment with a zero-amount refund keeps the total.
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-09-10 10:00:00', 0),
(1, '2022-09-11 10:00:00', 150),
(1, '2022-09-11 11:00:00', 0);
SELECT CASE WHEN (
    SELECT count(*) FROM client.fn_client_daily_payments(1, '2022-09-10', '2022-09-11')
) = 2 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-09-10', '2022-09-11') WHERE dt = '2022-09-10'
) = 0 AND (
    SELECT total_amount FROM client.fn_client_daily_payments(1, '2022-09-10', '2022-09-11') WHERE dt = '2022-09-11'
) = 150
   THEN 'PASS' ELSE 'FAIL' END AS test_17_zero_amounts; -- PASS expected

-- ============================================================================
-- Restore the original example dataset so downstream consumers (e.g. 03_demo.sql)
-- always see the canonical data regardless of which script ran before.
-- ============================================================================
TRUNCATE TABLE client.payments;
INSERT INTO client.payments (ClientId, Dt, Amount) VALUES
(1, '2022-01-03 17:24:00', 100),
(1, '2022-01-05 17:24:14', 200),
(1, '2022-01-05 18:23:34', 250),
(1, '2022-01-07 10:12:38', 50),
(2, '2022-01-05 17:24:14', 278),
(2, '2022-01-10 12:39:29', 300);
