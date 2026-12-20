-- ============================================================================
-- Task 2: Table-valued function — daily payment totals per client.
-- DBMS: PostgreSQL 16
--
-- The function returns daily payment totals for a given ClientId and date
-- interval (type date). If there were no payments on a day, it returns 0.
-- The interval can span multiple years.
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 1. Schema and payments table
-- ----------------------------------------------------------------------------
CREATE SCHEMA IF NOT EXISTS client;

DROP TABLE IF EXISTS client.payments;
CREATE TABLE client.payments
(
    Id       bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY, -- PK
    ClientId bigint      NOT NULL,
    Dt       timestamp(0) WITHOUT TIME ZONE NOT NULL, -- datetime2(0) -> timestamp(0)
    Amount   money       NOT NULL
);

-- Index for the function query: filter by client + range scan on payment date.
-- INCLUDE (Amount) makes it covering: the daily-sums step can be served
-- entirely from the index (index-only scan), without touching the table heap.
CREATE INDEX IF NOT EXISTS ix_client_payments_client_dt
    ON client.payments (ClientId, Dt)
    INCLUDE (Amount);

-- ----------------------------------------------------------------------------
-- 2. Table-valued function
-- ----------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION client.fn_client_daily_payments(
    p_client_id bigint,   -- client id
    p_sd        date,     -- start of the interval (inclusive)
    p_ed        date      -- end of the interval (inclusive)
)
RETURNS TABLE (Dt date, total_amount numeric)
LANGUAGE plpgsql
STABLE
SET search_path = client, public
AS
$$
BEGIN
    -- Guard against swapped interval bounds: if Sd > Ed, the result is empty.
    IF p_sd > p_ed THEN
        RETURN;
    END IF;

    RETURN QUERY
    WITH calendar AS (
        -- Generate every date in [Sd..Ed], one row per day.
        -- generate_series builds a continuous timestamp sequence with a
        -- 1-day step, then we cast it back to date.
        SELECT d::date AS Dt
        FROM generate_series(p_sd::timestamp, p_ed::timestamp, interval '1 day') AS g(d)
    ),
    daily AS (
        -- Payment totals per day. Grouping key is the calendar date derived
        -- from the timestamp column Dt (time part is dropped by casting to date).
        SELECT p.Dt::date                        AS Dt,
               COALESCE(SUM(p.Amount::numeric), 0) AS total_amount
        FROM client.payments p
        WHERE p.ClientId = p_client_id
          AND p.Dt >= p_sd::timestamp         -- >= Sd 00:00:00
          AND p.Dt <  (p_ed + 1)::timestamp   -- < (Ed + 1 day) 00:00:00 => Ed included
        GROUP BY p.Dt::date
    )
    -- LEFT JOIN of the calendar with actual totals: days without payments get 0.
    SELECT c.Dt,
           COALESCE(d.total_amount, 0)::numeric AS total_amount
    FROM calendar c
    LEFT JOIN daily d ON d.Dt = c.Dt
    ORDER BY c.Dt;
END;
$$;