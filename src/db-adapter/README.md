# db-adapter

gRPC service that exposes EasyTrade's database behind a stable API. The storage
backend is pluggable: the gRPC layer depends only on interfaces, so a new
SQL dialect is added without touching the server or interface layers.

Exposes `/livez` (liveness) and `/readyz` (readiness, pings the DB) on port `8080`.

## Layout

```text
repository/
  interfaces.go       DBBackend composite interface + 9 repository interfaces
  constants.go        canonical table & column names
  errors.go           sentinel errors (ErrNotFound, …)
  sql/                single dialect-agnostic GORM backend (MSSQL + Postgres)
  sql/alert.go        AlertService persistence: Alerts table, budgeted CreateAlert, conditional TriggerAlert write
server/               gRPC handlers and register.go (wires handlers logic)
server/alert.go       AlertService gRPC handler (validation, NotFound and ResourceExhausted mapping)
config/               env config; DB_TYPE selects the backend
db/                   connect-with-retry helper
backend.go            (in package main) exports newDBBackend which switches on DB_TYPE
main.go               calls newDBBackend and server.Register to start the gRPC server
```

The schema + seed SQL for each backend lives outside this service, in
`src/db/<DB_TYPE>/` (e.g. `src/db/mssql/`, `src/db/postgres/`). `compose.dev.yaml`
builds the `db` container from `src/db/${DB_TYPE}`.

**AlertService** (contract [`../proto/alert_service.proto`](../proto/alert_service.proto))
persists the Portfolio Insights target-price and profit/loss alerts in the `Alerts` table on
both dialects. Its seven RPCs (CreateAlert, ListAlerts, GetAlert, UpdateAlertEnabled,
DeleteAlert, TriggerAlert, AcknowledgeAlert) are listed in
[`../proto/ADAPTER_SERVICES.md`](../proto/ADAPTER_SERVICES.md).
`TriggerAlert` is a single conditional `UPDATE` that matches `Id`, `ArmingRevision`,
`Enabled = true` and `TriggeredAt IS NULL`, and zero matching rows returns `triggered = false`
rather than an error, so each arming yields at most one trigger.
`ListAlerts` answers in one unary reply, so `CreateAlert` enforces an alert budget:
`repository.MaxAlertsPerAccount` (100) alerts per account and `repository.MaxStoredAlerts`
(10,000) in the store, counted in every state; 10,000 maximal alerts take about 2.3 MB of the
caller's default 4 MiB receive limit. In one transaction, `CreateAlert` takes a lock that
serializes creates only (`sp_getapplock` on SQL Server, `pg_advisory_xact_lock` on PostgreSQL),
counts the account's alerts and then all alerts, and inserts, so concurrent creates never pass
the budget. A create past it returns `ResourceExhausted` with the fixed message
`account alert budget reached` or `alert store budget reached` and stores nothing; the caller's
deadline also ends a wait for the lock. Updates, triggers, deletes and lists take no such lock.
`UpdateAlertEnabled(true)` is the only operation that clears the trigger fields and increments
`ArmingRevision`. The table DDL lives in `src/db/postgres/sql-scripts/13-alerts.sql` and
`src/db/mssql/sql-scripts/sql-alerts.sql` (see [`../db/README.md`](../db/README.md)).

Portfolio Insights endpoints, the `portfolio-insights-enabled` flag, configuration variables, the database-recreate note and the demo walkthrough: see [Portfolio insights (demo feature)](../../README.md#portfolio-insights-demo-feature).

## Add a new backend

The `newDBBackend` function in `backend.go` is the extension point. The server layer never needs to change.

### Option A — new SQL dialect (GORM-supported)

`repository/sql` already handles any GORM dialector. Add a constructor in
`repository/sql/backend.go`:

```go
func NewMySQLBackend(cfg config.DatabaseConfig) (repository.DBBackend, error) {
    return newBackend(cfg, mysql.Open(cfg.Url))
}
```

Then wire it up in `backend.go` (next to `main.go`):

```go
func newDBBackend(cfg config.DatabaseConfig) (repository.DBBackend, error) {
    switch cfg.Type {
    // ...
    case "mysql":
        return sqlrepo.NewMySQLBackend(cfg)
    // ...
    }
}
```

> **MSSQL/Postgres-specific notes in `repository/sql`:**
> - Identifier quoting — `q()`/`qcol()` in `helpers.go` wrap PascalCase names in
>   double-quotes (works on both dialects; Postgres folds unquoted to lower-case).
> - UUID round-trip on MSSQL — the provider injects `guid conversion=true` into the
>   DSN so `go-mssqldb` reorders mixed-endian bytes before handing off to `*uuid.UUID`.
> - DB-generated PKs — `gorm:"primaryKey;default:(-)"`; a nil `*uuid.UUID` makes GORM
>   omit the column so the DB `DEFAULT` fires and the value is read back via
>   `OUTPUT`/`RETURNING`.

### Option B — entirely new database (non-SQL)

Create a new package `repository/<name>/` that exposes a constructor returning a `repository.DBBackend`: a backend that implements `Ping(ctx)` and one accessor per repository interface (`Account()`, `Balance()`, `CreditCard()`, `Instrument()`, `Package()`, `Pricing()`, `Product()`, `Trade()`, `Alert()`), each returning its own implementation of one of the 9 repository interfaces from `repository/interfaces.go`.

```go
// repository/<name>/backend.go
package name

import "github.com/dynatrace/easytrade/dbadapter/repository"

func NewBackend(cfg config.DatabaseConfig) (repository.DBBackend, error) {
    // open connection, return a DBBackend implementation
}
```

Then add it to the switch statement in `backend.go`:

```go
    case "<name>":
        return customrepo.NewBackend(cfg)
```

Use the table/column name constants from `repository/constants.go` — never
hard-code identifiers. `go build ./...` must pass; the `var _ repository.XRepository`
assertions in each file catch any unimplemented method at compile time.

### Both options: add DB schema + seed

Add a `src/db/<name>/` directory (Dockerfile + schema/seed scripts) keeping table
and column names identical to `repository/constants.go`. Set `DB_TYPE=<name>` and
`DB_URL=...` to run.

## Common commands

```bash
sh generate-proto.sh   # regenerate gRPC stubs from src/proto/*.proto → proto/*.pb.go
go build ./...
go test ./...
go run .
go mod tidy
```

`generate-proto.sh` compiles all `../proto/*.proto` files and writes the generated Go stubs into `proto/`; requires `protoc`, `protoc-gen-go`, and `protoc-gen-go-grpc` on `PATH`. Re-run it whenever the shared proto files change.

[`../proto/ADAPTER_SERVICES.md`](../proto/ADAPTER_SERVICES.md) lists every adapter operation and which services consume it.

### Real-database tests

Run in `src/db-adapter` once per dialect, with that dialect's block below, while the dev stack's
`db` runs on that dialect (it publishes 1433 and 5432); the password is read from the repository
`.env` at run time.

MSSQL (the default `DB_TYPE`):

```bash
DB_PASSWORD="$(sed -n 's/^DB_PASSWORD=//p' ../../.env)"
DB_TYPE=mssql DB_URL="sqlserver://sa:${DB_PASSWORD}@localhost:1433?database=TradeManagement&encrypt=disable" \
  go test ./repository/sql/ -run TestAlertRepository -args -integration
```

PostgreSQL (a stack started with `DB_TYPE=postgres`):

```bash
DB_PASSWORD="$(sed -n 's/^DB_PASSWORD=//p' ../../.env)"
DB_TYPE=postgres DB_URL="postgres://postgres:${DB_PASSWORD}@localhost:5432/TradeManagement?sslmode=disable" \
  go test ./repository/sql/ -run TestAlertRepository -args -integration
```

The URLs take the password as `.env` holds it; percent-encode it first if it contains a
URL-reserved character (`@`, `:`, `/`, `?` or `#`).

Plain `go test ./...`, which the Dockerfile also runs, needs no database. It runs the
`AlertService` handler tests in `server/alert_test.go` and the unit tests in
`repository/sql/alert_test.go` that need no database, and skips only the `TestAlertRepository_*`
cases, which connect to the database in `DB_TYPE` and `DB_URL`. Those run only when the test
binary receives `-integration`, and with `-integration` but no `DB_URL` they fail rather than
skip. They reuse the `DB_TYPE` and `DB_URL` settings from [Config](#config), so no new
environment variable is involved. Pass `-args -integration` only to `./repository/sql/`, because
the other packages do not define the flag.

Most `TestAlertRepository_*` cases create their alerts on the seeded owner account
`a0000000-0000-4000-8000-000000000000` and first instrument `c0000000-0000-4000-8000-000000000001`,
which have the same ids on both dialects. `TestAlertRepository_listFilters_apply` also creates one
on the seeded account `james_norton`, whose id it looks up by username.

Seven cases, the five alert budget cases among them, create disposable accounts of their own
through the account repository, on the seeded Starter package, whose `Origin`, `Username` and
`Email` start with `alert-repository-test-<uuid>`, unique to each account. In
`TestAlertRepository_serverMalformedUUID_invalidArgumentRowUnchanged`, each malformed-id
`CreateAlert` case sends the id of its own account, so any row a refused create stored would be
on that account. `TestAlertRepository_accountPurged_alertsDeletedByCascade`
purges one such account through `AccountService`'s `DeleteAccountsOlderThan`, the call the hourly
`AGGREGATOR` purge makes, to prove the `ON DELETE CASCADE` of `FK_Alerts_Accounts` while a second
account and its alert survive.

Each case deletes the alerts it created, by their ids, when it ends. A disposable account's
cleanup deletes every alert on it by id and then the account by id, so a leftover account is
found by the `alert-repository-test-` prefix of its `Origin`.

A case's list assertions find its own alerts by id and otherwise only check that rows the request
must exclude or must not store are absent: another account's, ones naming an unknown account or
instrument, or, after a create the adapter must refuse, any alert on the case's own disposable
account. Other rows in the table therefore do not change the outcome.

The budget cases lower the limits on a repository of their own instead of filling the table, and
the store cases set the store limit from the rows stored as they start, so no other client may
create or delete alerts while those run. Keep `portfolio-insights-enabled` off while they run,
with every evaluation cycle that started while it was on finished, or let no broker-service use
that database, so that no broker evaluates their alerts.

## Config

| Env var | Default | Purpose |
|---|---|---|
| `DB_TYPE` | `mssql` | Selects the registered backend |
| `DB_URL` | – | Connection string |
| `DB_CONNECT_TIMEOUT` | `5m` | Total connect-retry window |
| `DB_RETRY_INTERVAL` | `10s` | Delay between attempts |
| `GRPC_PORT` | `50051` | gRPC listen port |

Portfolio Insights adds no db-adapter variable.
