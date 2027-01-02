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
#   postgres-connection-budget.sh watch-start               sample client connections every second, in the background
#   postgres-connection-budget.sh watch-report              stop sampling; write peaks and headroom to the job summary
#
# What is measured: client connections, EXCLUDING the monitor's own (one superuser connection per sample), split into
# all of them and the non-superuser ones. Headroom is reported against the capacity that matters for the runtime-role
# tests: non-superuser roles can use max_connections - superuser_reserved_connections - reserved_connections, read from
# the server itself.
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
        sql "SELECT count(*) || ',' || count(*) FILTER (WHERE NOT coalesce(r.rolsuper, false))
             FROM pg_stat_activity a LEFT JOIN pg_roles r ON r.oid = a.usesysid
             WHERE a.backend_type = 'client backend' AND a.pid <> pg_backend_pid()" >> "$samples" 2> /dev/null || true
        sleep 1
      done
    ) &
    echo $! > "$pidfile"
    echo "Recording client connections to ${samples}."
    ;;

  watch-report)
    if [[ -f "$pidfile" ]]; then
      kill "$(cat "$pidfile")" 2> /dev/null || true
    fi

    if [[ ! -s "$samples" ]]; then
      echo "::warning::No database connection samples were recorded."
      exit 0
    fi

    # The server's own settings, not assumptions: what non-superuser roles can actually use.
    max_connections="$(sql "SHOW max_connections")"
    superuser_reserved="$(sql "SHOW superuser_reserved_connections")"
    reserved="$(sql "SELECT coalesce(current_setting('reserved_connections', true), '0')")"
    usable=$((max_connections - superuser_reserved - reserved))

    count="$(grep -c ',' "$samples")"
    peak_total="$(cut -d, -f1 "$samples" | sort -n | tail -1)"
    peak_app="$(cut -d, -f2 "$samples" | sort -n | tail -1)"
    headroom=$((usable - peak_app))

    summary="Database connections during the tests (${count} samples, excluding this monitor's own connection):
- peak, all roles: ${peak_total} of max_connections ${max_connections}
- peak, non-superuser roles (the runtime-role tests): ${peak_app} of ${usable} usable (${max_connections} - ${superuser_reserved} superuser-reserved - ${reserved} reserved); headroom ${headroom}"
    echo "$summary"

    if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
      echo "$summary" >> "$GITHUB_STEP_SUMMARY"
    fi

    # Visible long before it becomes a failure: tests only fail once the capacity is actually exhausted.
    if ((peak_app * 4 >= usable * 3 || peak_total * 4 >= max_connections * 3)); then
      echo "::warning::Tests used ${peak_app} of ${usable} usable non-superuser connections (${peak_total} of ${max_connections} in all), over 75%. Review the test pools before the capacity runs out."
    fi
    ;;

  *)
    echo "usage: $0 apply <max_connections> | watch-start | watch-report" >&2
    exit 2
    ;;
esac
