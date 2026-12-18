# SQL Server in production — `VelQuery.SqlServer`

How to run VelQuery against SQL Server 2019/2022 and Azure SQL in production: connections, authentication,
timeouts, transactions, errors and retries, hosting, bulk loads, and the limits that apply. Per-feature test evidence
is in [provider-compatibility.md](../provider-compatibility.md#sql-server-wave-1--velquerysqlserver-microsoftdatasqlclient-711).

Driver: Microsoft.Data.SqlClient 7.1.1 (pinned centrally; Dependabot proposes updates). Runtime: .NET 10.

## Install

```bash
dotnet add package VelQuery.SqlServer
```

This one package brings `VelQuery.Core` (runtime), the `[VelQuerySql]` source generator, the VQ1xxx analyzers and the
`sqlserver` SQL dialect for build-time checks. Nothing else is required.

## Connect

```csharp
// Simplest: a connection string. Pooling is SqlClient's; VelQuery adds none.
await using var db = VelQuerySqlServer.CreateDataSource(connectionString);

// Per-connection configuration that a connection string cannot express (runs before each open).
await using var db = VelQuerySqlServer.CreateDataSource(connectionString, connection =>
{
    connection.AccessTokenCallback = tokenCallback;            // Microsoft Entra ID tokens
    connection.RetryLogicProvider = SqlConfigurableRetryFactory.CreateNoneRetryProvider();
});
```

Create **one data source per database for the application's lifetime** (a singleton) and a short-lived session per
unit of work. Disposing the data source disposes what it owns.

Recommended connection string settings:

| Setting | Recommendation | Why |
|---|---|---|
| `Encrypt` | `Mandatory` (default) or `Strict` (TDS 8.0, SQL Server 2022 / Azure SQL) | Never `Optional` outside loopback development |
| `TrustServerCertificate` | `false` | `true` disables certificate validation; only for local containers |
| `Max Pool Size` | Size to your concurrency (default 100) | Pool exhaustion waits up to `Connect Timeout`, then fails (see below) |
| `Connect Timeout` | 15–30 s | Also bounds how long an open waits for a free pooled connection |
| `Application Name` | Your service name | Shows in `sys.dm_exec_sessions`, Query Store and traces |
| `MultipleActiveResultSets` | Leave off | VelQuery never needs MARS; a session runs one operation at a time |
| `ConnectRetryCount` | Driver default | Idle connection resiliency only; it never replays a command |

## Authentication

| Mode | How | Status |
|---|---|---|
| SQL authentication | `User ID`/`Password`, or `SqlCredential` via the configure callback | Verified (integration tests) |
| Microsoft Entra ID (`Authentication=Active Directory Default`, `Managed Identity`, `Service Principal`, …) | Add the package **`Microsoft.Data.SqlClient.Extensions.Azure`** — SqlClient 7 no longer bundles Azure.Identity — then set `Authentication=` in the connection string | Not yet verified by a VelQuery test (needs an Azure tenant) |
| Entra ID with your own `TokenCredential` | Configure callback: `connection.AccessTokenCallback = async (ctx, ct) => …` | Not yet verified by a VelQuery test |
| Windows integrated / Kerberos | `Integrated Security=true` | Not yet verified by a VelQuery test |

Do not put tokens or passwords in logs: VelQuery never includes connection strings in exceptions, and you should keep
`Persist Security Info=false` (default).

## Timeouts and cancellation

- Precedence: per call (`session.Sql(...).WithTimeout(...)`) → `VelQueryOptions.DefaultTimeout` → driver default (30 s).
- A command timeout throws `VelQueryTimeoutException` (inner `SqlException` number -2) and the command is cancelled
  on the server.
- Your `CancellationToken` throws `OperationCanceledException` — never a timeout — and stops the running statement.
  It works during connection open, execution and between streamed rows.

## Transactions

```csharp
await using var session = db.CreateSession();
await using var tx = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
await session.ExecuteAsync("UPDATE ...", parameters, ct);
await tx.CommitAsync(ct);   // disposing without commit rolls back
```

A connection and transaction you pass to `CreateSession(connection, transaction)` remain yours: VelQuery never opens,
closes, commits or rolls them back.

## Errors and retries

VelQuery **never retries** (a timed-out write may already have committed). It tells your resilience policy what
happened:

| Exception | Meaning |
|---|---|
| `VelQueryTimeoutException` | Command timeout |
| `OperationCanceledException` | Your token cancelled the operation |
| `VelQueryProviderException` | Any other SqlClient error; the `SqlException` is `InnerException` (number, state, line) |
| `VelQueryProviderException.IsTransient` | True for deadlock victim (1205), lock timeout (1222), broken/refused connections, killed sessions (severity ≥ 20), and Azure SQL unavailable/failover/throttling (40613, 40501, 40197, 4060, 49918-49920, …) |
| `VelQueryMappingException` | A value or result shape does not fit your type (column and types named) |
| `VelQueryNoRowsException` / `VelQueryTooManyRowsException` | Cardinality contract broken |

A retry policy should require both `IsTransient` (or a timeout) **and** an operation you know is idempotent:

```csharp
catch (VelQueryProviderException ex) when (ex.IsTransient && operationIsIdempotent) { /* back off and retry */ }
```

Exception messages carry the query ID only. The inner `SqlException` message can contain values from the statement
(for example a failed conversion); log it only where that is acceptable.

**Pool exhaustion** is reported by SqlClient as `InvalidOperationException` ("Timeout expired … max pool size was
reached"), not a `SqlException`; VelQuery passes it through unchanged rather than guessing from message text. Treat it
as back-pressure: raise `Max Pool Size` or reduce concurrency.

## Hosting (dependency injection)

```csharp
builder.Services.AddVelQuerySqlServer(connectionString, o => o.DefaultTimeout = TimeSpan.FromSeconds(10));

// Several databases: keyed registrations, resolved with [FromKeyedServices("orders")] IVelQuerySession.
builder.Services.AddKeyedVelQuerySqlServer("orders", ordersConnectionString);
builder.Services.AddKeyedVelQuerySqlServer("reporting", reportingConnectionString);

// Configuration from the container (for example an Entra ID credential).
builder.Services.AddVelQuerySqlServer(sp =>
{
    var credential = sp.GetRequiredService<TokenCredential>();
    return VelQuerySqlServer.CreateDataSource(connectionString,
        c => c.AccessTokenCallback = async (ctx, ct) =>
        {
            var token = await credential.GetTokenAsync(new(["https://database.windows.net/.default"]), ct);
            return new SqlAuthenticationToken(token.Token, token.ExpiresOn);
        });
});
```

The data source is a singleton and sessions are scoped. Health checks: use the SqlClient-based checks of your choice
(for example `AspNetCore.HealthChecks.SqlServer`); VelQuery adds no network work of its own.

## Bulk loads

`session.BulkInsertAsync(...)` uses `SqlBulkCopy`: all-or-nothing by default (an internal transaction, or the
session's), check constraints enforced unless relaxed, cancellation returns the connection. See ADR-0013.

## Native AOT

`VelQuery.SqlServer` itself is AOT-compatible, but **Microsoft.Data.SqlClient 7.1.1 is not**: publishing a native
executable fails with trim/AOT errors inside the driver. Use JIT for SQL Server workloads until a SqlClient release
is AOT-clean; the smoke test in `tests/VelQuery.NativeAot.Smoke` tracks this.

## Tested matrix

| Environment | Where | Result |
|---|---|---|
| SQL Server 2022 (`mssql/server:2022-latest`), linux-x64 | CI (`ci.yml`) | Configured for every push to `main` and every PR; not yet confirmed green |
| Azure SQL Edge (SQL Server engine 15), linux-arm64 container on macOS arm64 | Local, 2026-12-18 | 145/145 integration tests pass |
| Azure SQL Database, Entra ID, Windows hosts | — | Not yet verified |

## Known limitations

- No implicit `IN (@list)` expansion: use a table-valued parameter (`SqlTableType<T>`) or `OPENJSON`.
- Output parameters are supported for runtime SQL (`QueryParameters.AddOutput`), not yet in generated contracts.
- Prepared commands are not used (SQL Server caches plans by parameterized text; VelQuery keeps string sizes stable).
- Unsigned integers and `sbyte` parameters are not supported by SqlClient.
