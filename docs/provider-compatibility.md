# Provider compatibility

Tracks what VelQuery supports per database provider, what has been verified, and on which exact versions (PRD §10,
§29 item 7). **A feature is "verified" only when an automated test on the listed driver/server/OS passed.** Code that
exists but has no passing test on a listed environment is "implemented, not yet verified". Nothing here is a support
claim for an untested combination (PRD §10.1 "important qualification").

Last updated: 2026-12-18 (VelQuery 0.1.0-alpha). For the full list of planned databases and support tiers see
[database-support.md](database-support.md).

## Legend

| Mark | Meaning |
|---|---|
| Verified | Automated test passed on the environment named in the row's evidence column |
| Smoke | Exercised end-to-end with result checks by the benchmark suite's global setup (not a semantics test suite) |
| Implemented | Code exists; not yet verified by a test on a listed environment |
| Not yet verified | Not tested at all; no claim |
| Not started | No implementation |
| Unsupported | Deliberately not supported (see ADR) |

## Environments seen so far

| ID | Server | Driver | Runtime / OS | Notes |
|---|---|---|---|---|
| E1 | Azure SQL Edge 1.0.7 (SQL Server engine 15.0.2000.1574, arm64) in Docker (Colima) | Microsoft.Data.SqlClient 7.1.1 | .NET 10.0.5, macOS 26.5.1 arm64 (JIT) | Benchmark run 2026-10-10. SQL Edge is *not* SQL Server 2022; the x64 SQL Server 2022 image does not start under QEMU on this host. |
| E2 | Azure SQL Edge (latest, arm64) via Testcontainers | Microsoft.Data.SqlClient 7.1.1 | .NET 10, macOS arm64 (JIT) | `tests/VelQuery.SqlServer.IntegrationTests`, 145/145 passed 2026-12-18 |
| E3 | PostgreSQL 17 (`postgres:17-alpine`, arm64) via Testcontainers | Npgsql 10.0.3 | .NET 10, macOS arm64 (JIT) | `tests/VelQuery.PostgreSQL.IntegrationTests`, 74/74 passed 2026-12-18 |
| CI | SQL Server 2022 (`mssql/server:2022-latest`) and PostgreSQL 17, linux-x64 | as above | .NET 10, ubuntu-latest | Configured in `.github/workflows/ci.yml`; **no green run recorded yet** |

SQL Server 2022 (x64), Azure SQL Database and Windows hosts: **not yet verified** until the CI row has a green run.

## SQL Server (wave 1) — `VelQuery.SqlServer`, Microsoft.Data.SqlClient 7.1.1

| Capability | PRD | Status | Evidence / notes |
|---|---|---|---|
| Buffered query (`QueryAsync`) | VQ-FR-002 | Verified (E2) | `CardinalityTests`; descriptor, generated and runtime-SQL paths |
| First / Single / OrDefault variants | VQ-FR-003/004 | Verified (E2) | `CardinalityTests`: 0, 1 and 2+ rows for each variant |
| Scalar (`ExecuteScalarAsync`) | VQ-FR-005 | Verified (E2) | NULL, no-row and narrowing semantics |
| Non-query (`ExecuteAsync`) | VQ-FR-006 | Verified (E2) | Server-reported counts; `-1` passed through unchanged under `SET NOCOUNT ON` |
| Typed parameters and NULLs | VQ-FR-007/008 | Verified (E2) | `ParameterMetadataTests`, `TypeFidelityTests`: nvarchar/varchar, decimal(p,s), datetime2(7), datetimeoffset, uniqueidentifier, varbinary(max), bit, tinyint–bigint |
| String/binary size bucketing (4000/8000/MAX) | §9.4 | Verified (E2) | One cached plan across value lengths (`Strings_of_different_lengths_share_one_cached_plan`) |
| Long Unicode (non-BMP) and high-precision decimal | §18.1 | Verified (E2) | No truncation, `decimal(38,18)` exact |
| Strict mapping (NULL, missing, duplicate alias, lossy) | VQ-FR-016 | Verified (E2) | `StrictMappingTests`; messages carry no values |
| Unsigned integer / `sbyte` parameters | — | Unsupported by SqlClient | Fail at execution time (ADR-0005) |
| Cancellation (connect / execute / read) | VQ-FR-009 | Verified (E2) | `TimeoutAndCancellationTests`, including waiting on an exhausted pool |
| Command timeout precedence | VQ-FR-010 | Verified (E2) | Per call → session → options; every operation kind; `Number -2` → `VelQueryTimeoutException` |
| Caller-owned connection / transaction | VQ-FR-001/011 | Verified (E2) | Never closed, committed or rolled back by VelQuery |
| Session transaction (`BeginTransactionAsync`) | VQ-FR-012 | Verified (E2) | Commit, rollback on dispose, isolation level applied |
| Streaming: full, early exit, consumer and mapper failure (row 37), bounded memory | VQ-FR-013/027 | Verified (E2) | `StreamingTests`, `PoolHygieneTests` with pools of one connection |
| Multiple result sets; errors in later statements | VQ-FR-021 | Verified (E2) | `MultiResultTests` |
| Stored procedures, output / input-output / return values | VQ-FR-023 | Verified (E2) (runtime SQL) | `StoredProcedureTests`; generated contracts have no output-parameter hook yet |
| Transient classification (`VelQueryProviderException.IsTransient`) | §13 | Verified (E2) | Deadlock 1205 and killed session → transient; 2627 and 18456 → not (`ErrorContractTests`) |
| Session killed mid-stream | §13 | Verified (E2) | Yielded rows kept, enumeration fails, pool hands out a healthy connection |
| Pool exhaustion | §13 | Verified (E2) | SqlClient's `InvalidOperationException` after `Connect Timeout`, passed through unchanged |
| Concurrency (64 clients, pool of 8, mixed faults) | §18 | Verified (E2) | No leaks; every pooled connection reusable afterwards |
| Encrypted connections (`Encrypt=Mandatory`) | VQ-SEC | Verified (E2) | `encrypt_option = TRUE`; `Strict` and certificate validation not yet verified |
| Per-connection configuration (`SqlCredential`, token callback, retry provider) | — | Verified (E2) for `SqlCredential` and retry provider | Entra token callback not yet verified (needs a tenant) |
| Dependency injection (singleton, scoped, keyed, factory) | — | Verified (E2) | `ConcurrencyAndHostingTests` |
| Identifier quoting (`QuoteIdentifier`) | VQ-FR-042 | Verified (E2) | `Quoted_identifier_payload_cannot_escape_brackets` |
| Prepared commands | VQ-FR-040, D-11 | Not started | Capability flag advertised, not used |
| Table-valued parameters (`SqlTableType<T>`) | §9.4 | Verified (2026-10-29) | Streamed `SqlDataRecord`s (no `DataTable`), runtime SQL and generated contracts, empty tables, nulls, dates, enums; lossy decimals rejected. No implicit `IN` list expansion (by design) |
| Command batches (`CreateBatch`, one round trip) | — | Verified (2026-10-29) | `DbBatch`: per-command affected counts, failing command identified by SqlClient, atomic inside a transaction |
| Bulk insert (`SqlBulkCopy`) | ADR-0013 | Verified (E2) | `BulkInsertTests`: atomic by default, constraints, session transaction, cancellation |
| Generated binders/mappers (`[VelQuerySql]`) | VQ-FR-018/019 | Verified (E2) | `GeneratedContractTests`: sequential access, shuffled order, strict NULL |
| Package install (provider package only brings generator, analyzers, dialect) | §18 | Verified (local feed) | `tests/PackageConsumer`, also run by CI after `pack` |

### Native AOT (SQL Server)

**Unsupported with Microsoft.Data.SqlClient 7.1.1.** Publishing `tests/VelQuery.NativeAot.Smoke` with SQL Server
included fails with IL2026/IL3050 errors raised *inside the driver* (System.Text.Json use in enclave and vector
support, `DiagnosticSource.Write<T>` listeners, reflection-based authentication-provider and retry-logic loading).
VelQuery.SqlServer itself is `IsAotCompatible` and warning-free; the status changes when a SqlClient release is AOT-clean.
Re-check with: `dotnet publish tests/VelQuery.NativeAot.Smoke -c Release -r <rid>` after re-adding the SqlServer reference.

### Authentication matrix (JIT)

| Mode | Status |
|---|---|
| SQL authentication (user/password, `SqlCredential`) | Verified (E2) |
| Integrated / Kerberos | Not yet verified |
| Microsoft Entra ID (password, service principal, managed identity, default) | Not yet verified. SqlClient 7 needs the `Microsoft.Data.SqlClient.Extensions.Azure` package for these modes |
| Encrypt=Mandatory (self-signed, `TrustServerCertificate=true`) | Verified (E2) |
| Encrypt=Strict / certificate validation | Not yet verified |

## PostgreSQL (wave 2) — `VelQuery.PostgreSQL`, Npgsql 10.0.3

Evidence: `tests/VelQuery.PostgreSQL.IntegrationTests` (74 tests, E3) against the official `postgres:17-alpine` image,
which runs natively on ARM64 and x64 (the real engine, unlike the SQL Edge stand-in used for SQL Server on ARM64).
Status is **preview** until the full parity matrix passes on CI (PRD D-04).

| Capability | Status | Notes |
|---|---|---|
| Buffered query, First/Single/OrDefault, scalar, execute | Verified | `count(*)` is `bigint`; narrowing to `int` is range-checked |
| Generated `[VelQuerySql]` contracts (SequentialAccess, shuffled SELECT order, strict NULL) | Verified | Same contracts as SQL Server; lower-case column names match case-insensitively |
| Types: int2/4/8, numeric, bool, text (Unicode), uuid, timestamp, timestamptz, date, time, bytea | Verified | `timestamptz` → UTC `DateTime` → `DateTimeOffset` (lossless); `date` → `DateOnly`; `time` → `TimeOnly`. `numeric` beyond .NET `decimal` range is a driver error |
| Parameters: inference, NULL, `DateTimeOffset` | Verified | Non-zero offsets are sent as the same instant in UTC (timestamptz stores instants) |
| Injection resistance | Verified | Includes dollar-quote payloads |
| Multiple result sets; error in a later statement | Verified | |
| Procedures via `AsStoredProcedure()` (CALL), INOUT parameters | Verified | PostgreSQL functions are called with plain `SELECT` |
| Command timeout / caller cancellation | Verified | Timeout → `VelQueryTimeoutException` (NpgsqlException + TimeoutException, or SQLSTATE 57014) |
| Streaming 100k rows; early exit; pool hygiene | Verified | Pool of 1–2 connections after faults, cancellations and early exits |
| Session transactions; caller-owned connection/transaction | Verified | |
| Command batches (`CreateBatch`, one round trip) | Verified (2026-10-29) | `DbBatch` with per-command counts. Npgsql does not name the failing command, so errors carry the batch's query ID |
| Bulk insert (`BulkInsertAsync`, binary COPY) | Verified | Always all-or-nothing; constraints and triggers always apply. 1M rows ≈ 0.60 s vs 0.58 s raw Npgsql COPY on the dev VM |
| Generator SQL scanning of PostgreSQL syntax | Verified | `postgresql` dialect (set by the package): dollar quotes, `E'…'`, `::` casts, `ARRAY[…]`, `?`/`@@` operators; `$1` placeholders → VQ1022 |
| Arrays: `ANY(@ids)` parameters, array columns | Verified (E3) | `long[]`, `string[]`, `Guid[]`, empty arrays; array columns map to `T[]`. Arrays with NULL elements are a `VelQueryMappingException` naming the column (driver cannot box them) |
| More types: real, float8, char(n), varchar(n), jsonb (as text), interval → `TimeSpan`, smallint → enum, numeric scale 28 | Verified (E3) | `TypeAndArrayTests`; out-of-range and fractional values fail instead of being coerced |
| Timestamp rules | Verified (E3) | Unspecified `DateTime` → `timestamp`; UTC `DateTime` → `timestamptz`; UTC kind preserved on read |
| Streaming faults: consumer and mapper failure (row 37), cancellation before the first row and between rows, bounded memory | Verified (E3) | `StreamingFaultTests` with pools of one connection |
| Cancellation during connection open (exhausted pool) | Verified (E3) | |
| Timeout precedence and every operation kind; `statement_timeout` | Verified (E3) | Server-side 57014 → `VelQueryTimeoutException`; caller cancellation never reported as timeout |
| Isolation levels; session dispose rolls back; caller-owned commit | Verified (E3) | `TransactionAndTimeoutTests`; aborted transaction (25P02) is surfaced, not hidden |
| Transient classification (`VelQueryProviderException.IsTransient`) | Verified (E3) | Serialization failure 40001, deadlock 40P01, terminated backend → transient; 23505 → not (`ErrorContractTests`) |
| Backend terminated mid-stream | Verified (E3) | Yielded rows kept, enumeration fails, pool recovers |
| Pool exhaustion | Verified (E3) | `VelQueryTimeoutException` after `Timeout` |
| Error messages never echo values | Verified (E3) | Canary in provider message and mapping failures |
| Concurrency (64 clients, pool of 8, mixed faults) | Verified (E3) | No leaks |
| Dependency injection (singleton, scoped, keyed, container-owned `NpgsqlDataSource`) | Verified (E3) | `ConcurrencyAndHostingTests` |
| snake_case column → PascalCase member | Verified (E3) | Names match ignoring case and underscores (ADR-0004), generated and reflection paths; two spellings of one member rejected (`SnakeCaseMappingTests`) |
| Package install (provider package only brings generator, analyzers, dialect) | Verified (local feed) | `tests/PackageConsumer` |
| Native AOT | Verified (osx-arm64, 2026-10-20) | `tests/VelQuery.NativeAot.Smoke` published with zero trim/AOT warnings and passed against PostgreSQL 17 (generated contracts, runtime SQL, streaming, transactions, strict NULL, binary COPY). linux-x64/win-x64 run in CI (`.github/workflows/ci.yml`) once the repository is hosted |

## SQLite (phase 1) — `VelQuery.Sqlite`, Microsoft.Data.Sqlite 10.0.13 (SQLite 3.53.3)

Evidence: `tests/VelQuery.Sqlite.IntegrationTests` (70 tests, temp-file / shared-cache databases, no Docker) on .NET 10,
macOS arm64. Status **preview** until CI.

| Capability | Status | Notes |
|---|---|---|
| Buffered query, First/Single/OrDefault, scalar, execute | Verified | Integers are Int64; narrowing is overflow-checked. DDL `ExecuteAsync` returns the driver's stale `sqlite3_changes()` |
| Generated `[VelQuerySql]` contracts (shuffled SELECT order, strict NULL, scalar, non-query) | Verified | Same contract shapes as SQL Server/PostgreSQL |
| Types via NativeConversions: integers, bool, decimal (TEXT), string, Guid (TEXT/BLOB), DateTime, DateTimeOffset, DateOnly, TimeOnly, TimeSpan, byte[], double/float, char, enums (incl. nullable scalars) | Verified | DateTime.Kind is not stored; driver coercions apply (REAL→int truncates, non-numeric TEXT→0/false); decimals in NUMERIC columns become REAL — use TEXT, and prefer STRICT tables. The opt-in reflection fallback does not use native conversions |
| Parameters, injection resistance | Verified | Parameter names are case-sensitive; an unbound placeholder throws the driver's `InvalidOperationException` |
| Multiple result sets; error in a later statement | Verified | |
| Stored procedures / output parameters | Unsupported | SQLite has none |
| Lock timeout (SQLITE_BUSY/LOCKED) → `VelQueryTimeoutException` | Verified | `CommandTimeout` bounds lock waits only, not running statements |
| Caller cancellation | Verified | Before execution, between rows, and mid-statement: the provider's interrupt hook calls `sqlite3_interrupt`, so a single long step (aggregate, sort) stops promptly with SQLITE_INTERRUPT inside `OperationCanceledException`. Lock waits are retried by the driver until `CommandTimeout` |
| Streaming 100k rows; early exit; connection hygiene | Verified | Every connection disposed (counted); the pool is unbounded and keyed by connection string |
| Session transactions; caller-owned connection/transaction | Verified | Plain `:memory:` is per connection — use a named shared-cache database or a pinned session |
| Command batches (`CreateBatch`) | Verified (2026-10-29) | Microsoft.Data.Sqlite has no `DbBatch`: commands run one at a time on one connection (in-process, so no round trip is lost); exact counts and failing command |
| Bulk insert (`BulkInsertAsync`, one transaction + prepared INSERT) | Verified | All-or-nothing (savepoint inside a session transaction). 1M rows ≈ 0.71 s, same as raw Microsoft.Data.Sqlite; multi-row VALUES measured slower |
| Generator SQL scanning of SQLite syntax | Verified | `sqlite` dialect (set by the package): `[…]`, backtick and `"…"` identifiers, non-nesting comments; `?`, `:name`, `$name` → VQ1022; differently-cased spellings are bound separately |
| Generic ADO.NET tier over `SqliteFactory` | Verified | No conversions unless `NativeConversions` is declared; BUSY/interrupt are plain provider errors |
| Native AOT | Verified (osx-arm64, 2026-10-20) | Native smoke executable passed (incl. bulk insert); zero trim/AOT warnings |

## MySQL / MariaDB (phase 1) — `VelQuery.MySql`, MySqlConnector 2.6.2

Evidence: `tests/VelQuery.MySql.IntegrationTests` (58 tests) on `mysql:8.4` (8.4.11) and `mariadb:11` (11.8.9) via
Testcontainers, macOS arm64. Status **preview** until CI.

| Capability | Status | Notes |
|---|---|---|
| Buffered query, First/Single/OrDefault, scalar, execute | Verified | `count(*)` is BIGINT; narrowing range-checked |
| Affected rows | Verified | Default = rows found (matched), like SQL Server/PostgreSQL; `UseAffectedRows=true` = rows changed |
| Generated `[VelQuerySql]` contracts (SequentialAccess, shuffled order, strict NULL, backtick identifiers) | Verified | |
| Types: tinyint…bigint unsigned, decimal, tinyint(1)→bool, utf8mb4 text, char(36)→Guid, binary, datetime(6), timestamp, date→DateOnly, time→TimeOnly/TimeSpan, json, longblob, float/double | Verified | `BIT(n)`→`ulong` (not bool); DATETIME→`DateTimeOffset` only with `DateTimeKind=Utc`; BINARY(16)→Guid only with an explicit `GuidFormat`; DECIMAL beyond .NET range → driver `FormatException` |
| Parameters, injection resistance | Verified | Includes backslash/backtick payloads; under `NO_BACKSLASH_ESCAPES` set `NoBackslashEscapes=true` (otherwise backslashes are doubled — data changes, no injection) |
| Multiple result sets; error in a later statement | Verified | |
| Stored procedures with IN / OUT / INOUT | Verified | |
| User variables | Verified | Require `AllowUserVariables=true` |
| Command timeout / server statement limit / caller cancellation | Verified | Timeout: `CommandTimeoutExpired`, 3024 (MySQL), 1969 (MariaDB). An interrupted `SLEEP()` returns 1 on MySQL |
| Lock wait timeout (1205), deadlock (1213), KILL QUERY (1317) | Verified | `VelQueryProviderException` with the error number preserved (concurrency conflicts, not timeouts) |
| Streaming 100k rows; early exit; pool hygiene (1–2 connections) | Verified | |
| Session transactions; caller-owned connection/transaction | Verified | |
| Command batches (`CreateBatch`) | Verified (2026-10-29) | MySqlConnector reports only a batch total, not per-command counts, so commands run one at a time on one connection: exact counts and failing command, but no round-trip saving |
| Bulk insert (`BulkInsertAsync`, LOAD DATA LOCAL) | Verified | All-or-nothing; skipped rows/warnings fail with `MySqlBulkInsertException` (counts and codes only) and roll back the load (savepoint inside a session transaction); local infile disabled → `VelQueryUnsupportedCapabilityException`. 1M rows ≈ 1.29 s vs 1.32 s raw `MySqlBulkCopy` |
| Generator SQL scanning of MySQL syntax | Verified | `mysql` dialect (set by the package): backslash escapes, backticks, `#` and `-- ` comments, executable comments, `@user_vars`; `?`/`:name` → VQ1022 |
| Native AOT | Verified (osx-arm64, 2026-10-20) | Native smoke executable passed against MySQL 8.4 (bulk not exercised: needs local infile); zero trim/AOT warnings |

## MongoDB (phase 3 pilot) — `VelQuery.MongoDB`, MongoDB.Driver 3.12.0

Evidence: `tests/VelQuery.MongoDB.IntegrationTests` (79 tests) on `mongo:8` as a single-node replica set via
Testcontainers, and `tests/VelQuery.MongoDB.Generators.Tests` (104 tests), macOS arm64. Status **preview** until CI.

| Capability | Status | Notes |
|---|---|---|
| Find (buffered, First/Single/OrDefault, stream), count, aggregate | Verified | Single checks for a second document (`limit: 2`) |
| Update / delete counts | Verified | Matched / modified / upserted id and deleted count exactly as the server reports |
| Generated contracts and VQ2001–VQ2017 diagnostics | Verified | Build-time JSON/Extended JSON parsing; exact diagnostic locations in all C# string forms |
| NoSQL-injection resistance | Verified | Operator-shaped strings match nothing in filters, `$in` and `$expr`; `$literal` wrapping in expressions |
| Mapping: string, bool, int, long, double, decimal/Decimal128, Guid (subtype 4), UTC DateTime (ms), ObjectId, byte[], enums, nullable forms, arrays/lists, nested/recursive documents, `BsonDocument` | Verified | Not supported: float, short, DateTimeOffset, DateOnly, TimeSpan, dictionaries, polymorphism, naming conventions |
| No global serializer registration | Verified | `BsonClassMap.IsClassMapRegistered` stays false |
| Transactions (commit, dispose → abort, guard, caller-owned session) | Verified | Requires a replica set or sharded cluster |
| Streaming with early exit; connection hygiene | Verified | Server cursors return to baseline |
| Timeouts | Verified | Server-side `maxTimeMS` on reads and on the `insert`/`update`/`delete` commands; client deadline one grace period later as a backstop |
| Bulk insert (ordered `insert` commands) | Verified | Built into pooled buffers with the generated serializer, split at 16 MiB / 100,000 documents. Not all-or-nothing outside a transaction (earlier documents stay); nothing commits inside one. 1M docs ≈ 1.24 s vs 1.89 s raw driver `InsertMany` |
| Retries | Verified | Off on VelQuery-created clients unless the connection string enables them; application-owned clients keep their settings |
| Native AOT | Unsupported | MongoDB.Driver is not AOT-safe |

## How to update this file

1. Add or update an environment row with exact server build, driver version, runtime and OS/RID.
2. Change a capability to "Verified" only with a link to the test (or CI job) that passed on that environment.
3. Record failures and exclusions explicitly; never delete a failed combination to make the table look green.
