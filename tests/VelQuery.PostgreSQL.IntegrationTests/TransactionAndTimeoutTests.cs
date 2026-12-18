using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

/// <summary>Transaction ownership, isolation and timeout precedence on PostgreSQL (VQ-FR-009..012).</summary>
public sealed class TransactionAndTimeoutTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, "read committed")]
    [InlineData(IsolationLevel.RepeatableRead, "repeatable read")]
    [InlineData(IsolationLevel.Serializable, "serializable")]
    public async Task Session_transaction_applies_the_isolation_level(IsolationLevel level, string expected)
    {
        await using var session = Session();
        await using var tx = await session.BeginTransactionAsync(level, Ct);

        Assert.Equal(expected, await session.ExecuteScalarAsync<string>("SHOW transaction_isolation", cancellationToken: Ct));
    }

    [Fact]
    public async Task Session_disposed_with_an_open_transaction_rolls_it_back()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY");
        await using (var session = Session())
        {
            _ = await session.BeginTransactionAsync(cancellationToken: Ct);
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1)", cancellationToken: Ct);
        }

        await using var check = Session();
        Assert.Equal(0L, await check.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: Ct));
    }

    [Fact]
    public async Task Explicit_rollback_then_a_new_transaction_on_the_same_session()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY");
        await using var session = Session();

        await using (var tx = await session.BeginTransactionAsync(cancellationToken: Ct))
        {
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1)", cancellationToken: Ct);
            await tx.RollbackAsync(Ct);
        }

        await using (var tx = await session.BeginTransactionAsync(cancellationToken: Ct))
        {
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (2)", cancellationToken: Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(2, await session.ExecuteScalarAsync<int>($"SELECT max(id) FROM {table}", cancellationToken: Ct));
        Assert.Equal(1L, await session.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: Ct));
    }

    [Fact]
    public async Task Caller_owned_transaction_commit_is_the_callers_decision()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY");
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using (var session = Fixture.CreateDataSource().CreateSession(connection, transaction))
            {
                await session.ExecuteAsync($"INSERT INTO {table} VALUES (1)", cancellationToken: Ct);
            }

            // Disposing the session neither committed nor rolled back.
            await using (var outside = Session())
            {
                Assert.Equal(0L, await outside.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: Ct));
            }

            await transaction.CommitAsync(Ct);
        }

        await using var check = Session();
        Assert.Equal(1L, await check.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: Ct));
    }

    [Fact]
    public async Task Timeout_applies_to_every_operation_kind()
    {
        await using var session = Session();
        var timeout = TimeSpan.FromSeconds(1);
        const string slow = "SELECT 1 AS id, 'x' AS name FROM pg_sleep(5)";

        await Assert.ThrowsAsync<VelQueryTimeoutException>(() => session.Sql(slow).WithTimeout(timeout).QueryAsync<IdName>(Ct));
        await Assert.ThrowsAsync<VelQueryTimeoutException>(() => session.Sql(slow).WithTimeout(timeout).QuerySingleAsync<IdName>(Ct));
        await Assert.ThrowsAsync<VelQueryTimeoutException>(() => session.Sql(slow).WithTimeout(timeout).ExecuteScalarAsync<int>(Ct));
        await Assert.ThrowsAsync<VelQueryTimeoutException>(async () =>
        {
            await foreach (var _ in session.Sql(slow).WithTimeout(timeout).StreamAsync<IdName>(Ct))
            {
            }
        });
    }

    [Fact]
    public async Task Options_default_timeout_applies_and_a_per_call_timeout_overrides_it()
    {
        await using var session = Session(new VelQueryOptions { AllowDynamicFallback = true, DefaultTimeout = TimeSpan.FromSeconds(1) });

        await Assert.ThrowsAsync<VelQueryTimeoutException>(() => session.ExecuteAsync("SELECT pg_sleep(3)", cancellationToken: Ct));
        Assert.Equal(-1, await session.Sql("SELECT pg_sleep(1.5)").WithTimeout(TimeSpan.FromSeconds(10)).ExecuteAsync(Ct));
    }

    [Fact]
    public async Task Caller_cancellation_is_never_reported_as_timeout()
    {
        await using var session = Session();

        foreach (var operation in new Func<CancellationToken, Task>[]
        {
            t => session.QueryAsync<long>("SELECT 1::bigint FROM pg_sleep(10)", null, t),
            t => session.ExecuteScalarAsync<int>("SELECT 1 FROM pg_sleep(10)", cancellationToken: t),
            t => session.ExecuteAsync("SELECT pg_sleep(10)", cancellationToken: t),
        })
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(200));
            var stopwatch = Stopwatch.StartNew();

            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation(cts.Token));

            Assert.IsNotType<VelQueryTimeoutException>(ex.InnerException);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {stopwatch.Elapsed}");
        }
    }
}
