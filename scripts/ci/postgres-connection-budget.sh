#!/usr/bin/env bash
# The CI test database's connection budget, and a record of how much of it the tests really use.
#
# Why: the test assemblies run in parallel, and the test classes inside them too. Concurrency tests each hold a small pool
# of their own for the few seconds they run. Measured under CI-like parallelism, the server briefly holds ~65-90 client
# connections, almost all of them idle and only seconds old (a burst, not a leak). PostgreSQL's default of 100 leaves 97
# for non-superuser roles, which is what the restricted-runtime-role tests connect as. That was too little headroom:
# CI failed intermittently with 53300 "remaining connection slots are reserved". See docs/ci.md.
#
# This touches only CI's disposable service container. It never changes a production or development database setting.
#
#   postgres-connection-budget.sh apply <max_connections>   set the budget, restart the container, verify it took effect
#   postgres-connection-budget.sh watch-start               sample the client connection count every second, in the background
#   postgres-connection-budget.sh watch-report <budget>     stop sampling; write peak and headroom to the job summary
#
# Needs PG_CONTAINER (the service container id) and PGUSER (the service's superuser).
set -euo pipefail

: "${PG_CONTAINER:?PG_CONTAINER must name the PostgreSQL service container}"
: "${PGUSER:?PGUSER must name the service superuser}"

samples="${RUNNER_TEMP:-/tmp}/pg-connection-samples.txt"
pidfile="${RUNNER_TEMP:-/tmp}/pg-connection-sampler.pid"

sql() {
  docker exec "$PG_CONTAINER" psql -U "$PGUSER" -d postgres -Atc "$1"
}

case "${1:-}" in
  apply)
    budget="${2:?apply needs the max_connections value}"
    sql "ALTER SYSTEM SET max_connections = ${budget}" > /dev/null
    docker restart "$PG_CONTAINER" > /dev/null

    for _ in $(seq 1 60); do
      if docker exec "$PG_CONTAINER" pg_isready -U "$PGUSER" -q; then
        break
      fi
      sleep 1
    done

    actual="$(sql "SHOW max_connections")"
    echo "PostgreSQL max_connections is ${actual} (wanted ${budget})."

    if [[ "$actual" != "$budget" ]]; then
      echo "::error::The test database did not take the connection budget (max_connections=${actual}, wanted ${budget})."
      exit 1
    fi
    ;;

  watch-start)
    rm -f "$samples"
    (
      while true; do
        sql "SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend'" >> "$samples" 2> /dev/null || true
        sleep 1
      done
    ) &
    echo $! > "$pidfile"
    echo "Recording client connections to ${samples}."
    ;;

  watch-report)
    budget="${2:?watch-report needs the budget}"

    if [[ -f "$pidfile" ]]; then
      kill "$(cat "$pidfile")" 2> /dev/null || true
    fi

    if [[ ! -s "$samples" ]]; then
      echo "::warning::No database connection samples were recorded."
      exit 0
    fi

    peak="$(sort -n "$samples" | tail -1)"
    count="$(wc -l < "$samples")"
    headroom=$((budget - peak))
    line="Peak PostgreSQL client connections during the tests: ${peak} of ${budget} (headroom ${headroom}, ${count} samples)."
    echo "$line"

    if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
      echo "$line" >> "$GITHUB_STEP_SUMMARY"
    fi

    # Visible long before it becomes a failure: tests only fail once the budget is actually exhausted.
    if ((peak * 4 >= budget * 3)); then
      echo "::warning::Tests used ${peak} of ${budget} database connections (over 75%). Review the test pools before the budget runs out."
    fi
    ;;

  *)
    echo "usage: $0 apply <max_connections> | watch-start | watch-report <budget>" >&2
    exit 2
    ;;
esac
