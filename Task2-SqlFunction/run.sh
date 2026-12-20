#!/usr/bin/env bash
# Bash script to run and verify Task 2 (PostgreSQL in Docker).
set -e
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "=== Task 2: starting PostgreSQL and running tests ==="

docker compose -f "$DIR/docker-compose.yml" down -v >/dev/null 2>&1 || true
docker compose -f "$DIR/docker-compose.yml" up --build --abort-on-container-exit
EXIT=$?

docker compose -f "$DIR/docker-compose.yml" down -v >/dev/null 2>&1 || true

if [ $EXIT -eq 0 ]; then
  echo "DONE: function created and all tests passed (PASS)."
else
  echo "ERROR: tests exited with code $EXIT — see output above."
  exit $EXIT
fi