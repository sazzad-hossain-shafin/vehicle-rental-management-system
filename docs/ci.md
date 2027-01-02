# Continuous integration

The workflow in [.github/workflows/ci.yml](../.github/workflows/ci.yml) runs on every pull request and on every push to `main`. A newer run on the same branch cancels the older one. The workflow has read-only access to the repository (`permissions: contents: read`), uses no repository secrets, and publishes nothing.

## Jobs

| Job | Runs | Purpose |
|---|---|---|
| Quality checks | in parallel | Repository hygiene, formatting, NuGet vulnerabilities |
| Build and test | in parallel | Release build, all tests against PostgreSQL, skipped-test guard |
| Docker build and compose smoke test | after *Build and test* | Image builds, Compose stack, smoke test |
| Frontend checks | in parallel | Typecheck, lint, unit tests, build, npm audit |
| Frontend end-to-end | after *Frontend checks* | Playwright against the full stack |

All jobs run on `ubuntu-latest` with a timeout. Actions are pinned to full commit SHAs (the release is in a comment); Dependabot keeps them current.

## .NET setup

`actions/setup-dotnet` installs the SDK that [global.json](../global.json) selects (`global-json-file`), so CI follows the same rule as a developer machine, and caches NuGet packages, keyed on the project files.

### Which SDK

`global.json` asks for **SDK 10.0.405** with `"rollForward": "latestPatch"`:

- **The minimum is a security release.** 10.0.405 is the SDK that shipped with .NET 10.0.16 (December 2026). An older SDK is refused, so nobody builds or tests with a toolchain below that patch level.
- **Newer patches in the same feature band are used automatically** (10.0.406 and later). `latestPatch` picks the highest installed 10.0.4xx, and in CI `setup-dotnet` installs the highest 10.0.4xx available. Nobody is held back on an old patch, and security patches arrive without an edit.
- **A new feature band is a deliberate change** (for example 10.0.5xx), made in a pull request that updates `global.json`. It is not picked up silently. That keeps CI and developer machines on the same compiler and MSBuild feature set, so builds are reproducible across them.
- **Dependabot** (`dotnet-sdk`, weekly) is configured to propose SDK **version updates** to `global.json`. According to GitHub's ecosystem table (January 2027):
  - the ecosystem supports version updates (.NET Core 3.1 and later), **but not security updates**. A new SDK security release therefore arrives as an ordinary weekly version-update pull request, not as a Dependabot security alert;
  - GitHub does not document which `global.json` fields it changes or how it treats `rollForward`.

  Check each proposal's version and feature band before merging. Its behaviour here has not been observed yet.

When Microsoft ends support for the 4xx band, move `global.json` to the current supported band. .NET 10's supported bands are listed in its [release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json). The December 2026 release shipped 10.0.405 and 10.0.116.

### The SDK is not the production runtime

The SDK in `global.json` decides what **builds and tests** the code on a developer machine and in CI. It does **not** decide what runs in production:

- **The API image** runs on `mcr.microsoft.com/dotnet/aspnet:10.0`. The floating `10.0` tag moves to each patch release, so a rebuilt image gets the latest .NET runtime fixes. The Docker build uses `sdk:10.0` for compiling and never reads `global.json`, which is not in the build context.
- **A remaining difference, accepted for now:** `sdk:10.0` follows Microsoft's newest 10.0 SDK. When a new feature band ships (10.0.5xx), Docker builds move to it before `global.json` does, so the image can be compiled by a newer SDK than the one CI tests with. The runtime is unaffected. Both stay on .NET 10 and take its patches. If that gap matters later, pin the build stage to a band-specific tag, or copy `global.json` into the build context. Either is a separate change.
- **The migration bundle** is self-contained. It carries the runtime that `sdk:10.0` provides at image build time.
- **Tests** run on the runtime installed with the SDK. SDK 10.0.405 installs .NET 10.0.16, and a test host rolls forward to the latest installed 10.0 patch.

So runtime security comes from rebuilding the images and keeping the test machines patched. The vulnerability checks (NuGet and `npm audit`) cover the packages. The SDK minimum only guarantees that nobody builds and tests with a toolchain older than the current security release.

## Tests and PostgreSQL

The *Build and test* job starts a `postgres:17` service container with a health check and sets `VEHICLERENTAL_TEST_CONNECTION` to it. The credentials are throwaway values that exist only for that container. The database-backed tests create and drop their own uniquely named databases.

### The test database's connection budget

The test assemblies run in parallel, and so do the test classes inside them. Concurrency and isolation tests each use small pools of their own (1 to 8 connections) for the few seconds they run. Measured under CI-like parallelism (December 2026 to January 2027):
- the server briefly holds **65 to 90 client connections**;
- almost all are **idle and only seconds old**, which is a burst of short-lived pools, not a leak;
- no more than about 10 are ever active at once;
- no connection stays idle longer than 10 s, because test pools close idle connections after 10 s instead of Npgsql's default 300 s.

PostgreSQL's default `max_connections` is 100, of which 97 remain for non-superuser roles, and the restricted-runtime-role tests connect as non-superusers. That left only a few connections to spare, and CI failed intermittently with `53300: remaining connection slots are reserved`.

So the job sets the **service container's** `max_connections` to **200**, restarts it, and **fails if the setting did not take effect** (`scripts/ci/postgres-connection-budget.sh`). This is a CI-only test setting; no production or development database is configured by it. The job also samples connections every second during the tests. It excludes the monitor's own connection, and counts all roles and non-superuser roles separately. It then writes to the job summary:
- **the peak for all roles**, against `max_connections`;
- **the peak for non-superuser roles**, against the capacity they can actually use: `max_connections - superuser_reserved_connections - reserved_connections`, read from the server;
- **the remaining headroom**.

It warns when either peak passes 75%, so growth is visible long before it becomes a failure. Limiting test parallelism instead was rejected: it would slow every run and weaken the concurrency coverage, and the measurements show the demand is genuine, short-lived concurrency, not a leak.

Memory stays modest: an idle PostgreSQL backend uses a few MiB, and the measured container peak is recorded in the pull request that introduced the budget.

Without that variable the database tests are **skipped**, and `dotnet test` still exits successfully. To stop a lost connection from producing a green run, `scripts/ci/check-test-results.py` reads the TRX result files (not console text) and fails if there are no results, fewer result files than test projects, or any test that did not pass, including skipped ones. It does not hard-code a test count. The TRX files are uploaded as the `test-results` artifact.

## Docker verification

The *Docker* job generates a random `.env` with `scripts/init-env.sh` (values are masked in logs), validates and builds `compose.yaml` (the API and the migration image), starts the stack, and waits up to four minutes for PostgreSQL, the migration job and the API to be ready (`scripts/ci/wait-for-stack.sh`; it fails immediately if migration or the API exits). It then runs `scripts/smoke-test.sh`. On failure, container status and the last 300 log lines are uploaded as `compose-diagnostics`. Containers, networks and volumes are always removed.

## Frontend jobs

- **Frontend checks:** Node 24 (pinned by `frontend/.nvmrc`), `npm ci` from the lockfile, strict typecheck, ESLint, the Vitest tests, the production build, and `npm audit --audit-level=high` (high or critical advisories fail; this mirrors the NuGet policy).
- **Frontend end-to-end:** starts the full Compose stack (database, migrations, API and website) with throwaway secrets, installs Chromium, and runs the Playwright tests against it. On failure the Playwright report and container logs are uploaded. The stack and its volumes are always removed.

## Branch protection

The `Protect main` repository ruleset applies to `main` only. It blocks deletion and force pushes, requires changes to go through a pull request (no approving review is required, since there is a single maintainer; review threads must be resolved), and requires these checks to pass on a branch that is up to date with `main`:

- Quality checks
- Build and test
- Docker build and compose smoke test

There is no bypass actor, so even the owner uses pull requests. If CI itself is broken, the owner can still edit the ruleset in the repository settings. The workflow has no path filters, so every pull request reports all three checks. Action versions are updated by Dependabot pull requests that keep the full commit SHA pinning.

## Policies

- **Vulnerabilities**: `scripts/ci/check-vulnerabilities.py` uses `dotnet list package --vulnerable --include-transitive`. High and Critical findings fail the build; Moderate and Low are annotated as warnings; outdated packages never fail it. If the vulnerability data cannot be read, the check fails instead of passing silently.
- **Formatting**: only `dotnet format whitespace --verify-no-changes` is enforced. Style and analyzer rules are not, so the check will not demand large rewrites.
- **Repository hygiene**: `scripts/ci/check-repo-hygiene.sh` fails if env, key or certificate files are tracked, a private key or JWT-shaped token is present, `.env.example` holds secret values, an action is not SHA-pinned, or a workflow uses `pull_request_target`, repository secrets or write permissions. Personal identifiers are not scanned for in CI because listing them in a script would publish them; check those by hand before publishing.

## Running the checks locally

```bash
bash scripts/ci/check-repo-hygiene.sh
dotnet restore VehicleRentalManagementSystem.slnx
dotnet format whitespace VehicleRentalManagementSystem.slnx --verify-no-changes
python3 scripts/ci/check-vulnerabilities.py
dotnet build VehicleRentalManagementSystem.slnx -c Release --no-restore -warnaserror
# with VEHICLERENTAL_TEST_CONNECTION set to a PostgreSQL server (see the README)
dotnet test VehicleRentalManagementSystem.slnx -c Release --no-build --logger trx --results-directory TestResults
python3 scripts/ci/check-test-results.py TestResults tests
# Docker
bash scripts/init-env.sh && docker compose up -d --build
bash scripts/ci/wait-for-stack.sh && bash scripts/smoke-test.sh
docker compose down --volumes
```

## Limitations

- Hosted runs use `ubuntu-latest`, which GitHub is moving to a newer Ubuntu release in late October 2026; a future image change could need small fixes.
- The vulnerability check needs network access to NuGet's advisory data and can fail for outages (deliberately).
- The Docker job builds on one platform (linux/amd64) and publishes no images.
- There is no code coverage, static-analysis or end-to-end browser testing yet.
