# PostgreSQL in production — `VelQuery.PostgreSQL`

How to run VelQuery against PostgreSQL in production: connections, authentication and TLS, timeouts, transactions,
errors and retries, hosting, arrays, bulk loads, Native AOT, and the limits that apply. Per-feature test evidence is in
[provider-compatibility.md](../provider-compatibility.md#postgresql-wave-2--velquerypostgresql-npgsql-1003).

Driver: Npgsql 10.0.3 (pinned centrally; Dependabot proposes updates). Server: PostgreSQL 17 tested. Runtime: .NET 10.

## Install

```bash
dotnet add package VelQuery.PostgreSQL
```

This one package brings `VelQuery.Core` (runtime), the `[VelQuerySql]` source generator, the VQ1xxx analyzers and the
`postgresql` SQL dialect for build-time checks (dollar quotes, `::` casts, `$1` placeholders reported as VQ1022).

## Connect

```csharp
// Simplest: a connection string. Pooling is Npgsql's; VelQuery adds none.
await using var db = VelQueryPostgreSql.CreateDataSource(connectionString);

// An NpgsqlDataSource you configure (type mappings, password provider, logging, Native AOT slim builder).
var builder = new NpgsqlDataSourceBuilder(connectionString);
builder.UsePeriodicPasswordProvider(fetchToken, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5)); // e.g. IAM / Entra tokens
await using var npgsql = builder.Build();
await using var db = VelQueryPostgreSql.CreateDataSource(npgsql);   // VelQuery does not dispose it unless ownsDataSource: true
```

Create **one data source per database for the application's lifetime** and a short-lived session per unit of work.

Recommended connection string settings:

| Setting | Recommendation | Why |
|---|---|---|
| `SSL Mode` | `VerifyFull` (with `Root Certificate` if needed) | `Require` encrypts but does not verify the server; `Prefer`/`Disable` only for local development |
| `Maximum Pool Size` | Size to your concurrency and the server's `max_connections` (default 100) | Exhaustion waits `Timeout` seconds, then fails as a timeout (see below) |
| `Timeout` | 15 s | Connection open, including waiting for a free pooled connection |
| `Command Timeout` | Leave default (30 s) and set `VelQueryOptions.DefaultTimeout` | One place for timeout policy |
| `Application Name` | Your service name | Shows in `pg_stat_activity` and server logs |
| `Options` | e.g. `-c statement_timeout=30000` | Server-side limit as a backstop; reported as `VelQueryTimeoutException` |
| Behind PgBouncer (transaction mode) | `No Reset On Close=true`; avoid session state (`SET`, temp tables, advisory locks) across statements | The pooler hands each transaction to any server connection |

## Timeouts and cancellation

- Precedence: per call (`session.Sql(...).WithTimeout(...)`) → `VelQueryOptions.DefaultTimeout` → driver default.
- A command timeout throws `VelQueryTimeoutException`; so does a server-side `statement_timeout` (SQLSTATE 57014).
- Your `CancellationToken` throws `OperationCanceledException` — never a timeout — and Npgsql sends a cancel request
  to the server. It works during connection open, execution, and between streamed rows.

## Transactions

```csharp
await using var session = db.CreateSession();
await using var tx = await session.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
await session.ExecuteAsync("UPDATE ...", parameters, ct);
await tx.CommitAsync(ct);   // disposing without commit rolls back
```

After any error inside a transaction PostgreSQL rejects every further statement (SQLSTATE 25P02) until the transaction
is rolled back; VelQuery does not hide this or roll back for you. Connections and transactions you pass to
`CreateSession(connection, transaction)` remain yours.

## Errors and retries

VelQuery **never retries**. It tells your resilience policy what happened:

| Exception | Meaning |
|---|---|
| `VelQueryTimeoutException` | Command timeout, `statement_timeout`, or no pooled connection within `Timeout` |
| `OperationCanceledException` | Your token cancelled the operation |
| `VelQueryProviderException` | Any other Npgsql error; `InnerException` is the `PostgresException` (with `SqlState`) or `NpgsqlException` |
| `VelQueryProviderException.IsTransient` | Npgsql's own classification: I/O and connection loss (including a terminated backend), serialization failure (40001), deadlock (40P01), insufficient resources (53xxx), lock not available (55P03), server starting or shutting down |
| `VelQueryMappingException` | A value or result shape does not fit your type (column and types named) |

```csharp
catch (VelQueryProviderException ex) when (ex.IsTransient && operationIsIdempotent) { /* retry the whole transaction */ }
```

Serialization failures and deadlocks are expected under `RepeatableRead`/`Serializable`: retry the **whole
transaction**, not the failed statement. Exception messages carry the query ID only; the inner `PostgresException`
message can contain values (for example "invalid input syntax for type integer: …").

## Naming

snake_case columns map to PascalCase members with no configuration: column and member names match ignoring case and
underscores (`created_at` → `CreatedAt`, ADR-0004), in generated contracts, the reflection fallback and build-time
schema checks alike. Selecting two spellings of one name (`created_at` and `createdat`) is rejected as ambiguous.

## Arrays

```csharp
var rows = await session.QueryAsync<Order>(
    "SELECT id, total FROM orders WHERE id = ANY(@Ids)", new QueryParameters().Add("Ids", ids), ct);   // long[]
```

Array parameters (`int[]`, `long[]`, `string[]`, `Guid[]`, …) bind as PostgreSQL arrays, an empty array matches
nothing, and array columns map to `T[]` members. Arrays **with NULL elements** cannot be mapped (the driver cannot box
them); the result is a `VelQueryMappingException` naming the column. Use `array_remove(col, NULL)` or `COALESCE` in SQL.

## Hosting (dependency injection)

```csharp
builder.Services.AddVelQueryPostgreSql(connectionString, o => o.DefaultTimeout = TimeSpan.FromSeconds(10));

// Several databases: keyed registrations, resolved with [FromKeyedServices("orders")] IVelQuerySession.
builder.Services.AddKeyedVelQueryPostgreSql("orders", ordersConnectionString);

// Share an NpgsqlDataSource the container owns (for example from Npgsql.DependencyInjection's AddNpgsqlDataSource).
builder.Services.AddNpgsqlDataSource(connectionString);
builder.Services.AddVelQueryPostgreSql(sp => VelQueryPostgreSql.CreateDataSource(sp.GetRequiredService<NpgsqlDataSource>()));
```

The data source is a singleton and sessions are scoped. Health checks: use Npgsql-based checks of your choice
(for example `AspNetCore.HealthChecks.NpgSql`). Tracing and metrics: Npgsql's OpenTelemetry instrumentation
(`Npgsql.OpenTelemetry`) sees every command VelQuery sends.

## Bulk loads

`session.BulkInsertAsync(...)` uses binary `COPY`: always all-or-nothing, constraints and triggers apply. See ADR-0014.

## Native AOT

Supported. Build the data source with `NpgsqlSlimDataSourceBuilder` (add only the features you use) and pass it to
`VelQueryPostgreSql.CreateDataSource(dataSource)`. Verified with the native smoke test on osx-arm64; the same test is configured in CI
for linux-x64 (not yet confirmed green).

## Tested matrix

| Environment | Where | Result |
|---|---|---|
| PostgreSQL 17 (`postgres:17-alpine`), linux-x64 | CI (`ci.yml`) | Configured for every push to `main` and every PR; not yet confirmed green |
| PostgreSQL 17 (`postgres:17-alpine`), linux-arm64 container on macOS arm64 | Local, 2026-12-18 | 74/74 integration tests pass |
| Managed services (Azure Database for PostgreSQL, Amazon RDS/Aurora, Cloud SQL), PgBouncer, PostgreSQL 13–16 | — | Not yet verified |

## Known limitations

- Arrays with NULL elements cannot be mapped (see Arrays).
- `numeric` values outside .NET `decimal` range fail with a driver error; read them as text if you need them.
- Npgsql does not report which command of a batch failed, so batch errors carry the batch's query ID.
- Prepared statements are not used explicitly (Npgsql's automatic preparation can be enabled with
  `Max Auto Prepare` in the connection string).
