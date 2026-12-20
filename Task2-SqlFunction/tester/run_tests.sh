#!/usr/bin/env bash
# Run automated tests for the client.fn_client_daily_payments function from the tester container.
set -u

export PGPASSWORD=postgres
PSQL="psql -h postgres -U postgres -d payments -v ON_ERROR_STOP=1"

echo "=== Function demo ==="
$PSQL -f /scripts/03_demo.sql
DEMO=$?

echo ""
echo "=== Running automated tests (02_tests.sql) ==="
$PSQL -f /scripts/02_tests.sql -t -A | tee /tmp/test_results.txt
TEST_EXIT=$?

echo ""
if [ $DEMO -ne 0 ] || [ $TEST_EXIT -ne 0 ]; then
  echo "RESULT: FAIL (script execution error)"
  exit 1
fi

if grep -q FAIL /tmp/test_results.txt; then
  echo "RESULT: FAIL (some tests failed)"
  exit 1
fi

echo "RESULT: PASS — all tests passed successfully"
exit 0