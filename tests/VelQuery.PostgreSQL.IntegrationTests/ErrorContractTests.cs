using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

/// <summary>
/// PRD §13 failure modes on PostgreSQL: categorized errors with the provider exception preserved, transient
/// classification for the caller's retry policy (VelQuery never retries), mid-stream connection loss, pool exhaustion,
/// and messages that never echo values (VQ-SEC-003).
/// </summary>
public sealed class ErrorContractTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Constraint_violation_is_a_non_transient_provider_error_with_its_sqlstate()
    {
        await using var session = Session();

        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteAsync("INSERT INTO victims VALUES (1, 'dup')", cancellationToken: Ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Serialization_failure_is_transient_and_the_transaction_stays_with_the_caller_to_end()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY, v int NOT NULL");
        await using (var seed = Session())
        {
            await seed.ExecuteAsync($"INSERT INTO {table} VALUES (1, 0)", cancellationToken: Ct);
        }

        await using var first = Session();
        await using var tx = await first.BeginTransactionAsync(IsolationLevel.RepeatableRead, Ct);
        Assert.Equal(0, await first.ExecuteScalarAsync<int>($"SELECT v FROM {table} WHERE id = 1", cancellationToken: Ct));

        await using (var other = Session())
        {
            await other.ExecuteAsync($"UPDATE {table} SET v = 1 WHERE id = 1", cancellationToken: Ct);
        }

        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(() => first.ExecuteAsync($"UPDATE {table} SET v = 2 WHERE id = 1", cancellationToken: Ct));

        Assert.Equal(PostgresErrorCodes.SerializationFailure, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task Deadlock_victim_is_transient_and_the_other_transaction_completes()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY, v int NOT NULL");
        await using (var seed = Session())
        {
            await seed.ExecuteAsync($"INSERT INTO {table} VALUES (1, 0), (2, 0)", cancellationToken: Ct);
        }

        using var bothLocked = new Barrier(2);
        var results = await Task.WhenAll(LockInOrderAsync(1, 2), LockInOrderAsync(2, 1));

        var victim = Assert.Single(results, r => r is not null);
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, Assert.IsType<PostgresException>(victim!.InnerException).SqlState);
        Assert.True(victim.IsTransient);

        async Task<VelQueryProviderException?> LockInOrderAsync(int firstId, int secondId)
        {
            await using var session = Session();
            await using var tx = await session.BeginTransactionAsync(cancellationToken: Ct);
            await session.ExecuteAsync($"UPDATE {table} SET v = v + 1 WHERE id = {firstId}", cancellationToken: Ct);
            await Task.Run(() => bothLocked.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
            try
            {
                await session.ExecuteAsync($"UPDATE {table} SET v = v + 1 WHERE id = {secondId}", cancellationToken: Ct);
                await tx.CommitAsync(Ct);
                return null;
            }
            catch (VelQueryProviderException ex)
            {
                return ex;
            }
        }
    }

    [Fact]
    public async Task Backend_terminated_mid_stream_keeps_yielded_rows_fails_the_enumeration_and_the_pool_recovers()
    {
        var tag = "VelQuery.It.kill." + Guid.NewGuid().ToString("N")[..8];
        await using var dataSource = VelQueryPostgreSql.CreateDataSource(Fixture.ConnectionStringWith(b =>
        {
            b.MaxPoolSize = 1;
            b.Timeout = 5;
            b.ApplicationName = tag;
        }));
        await using var session = dataSource.CreateSession();

        var seen = 0;
        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(async () =>
        {
            // A lateral pg_sleep runs once per row, so the statement is still producing rows when it is terminated.
            await foreach (var _ in session.StreamAsync<long>("SELECT n FROM generate_series(1, 1000) n, LATERAL pg_sleep(0.01 + 0 * n)", null, Ct))
            {
                if (++seen == 5)
                {
                    await using var admin = Session();
                    Assert.True(await admin.ExecuteScalarAsync<bool>(
                        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = @Tag AND pid <> pg_backend_pid()",
                        new QueryParameters().Add("Tag", tag), Ct));
                }
            }
        });

        Assert.InRange(seen, 5, 999);
        Assert.True(ex.IsTransient, $"{ex.InnerException?.GetType().Name}: expected a transient connection failure");

        // The broken connection is discarded, not handed back by the pool.
        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Pool_exhaustion_respects_the_provider_timeout_and_is_reported_as_timeout()
    {
        await using var dataSource = VelQueryPostgreSql.CreateDataSource(Fixture.ConnectionStringWith(b =>
        {
            b.MaxPoolSize = 1;
            b.Timeout = 1;
            b.ApplicationName = "VelQuery.It.exhaust." + Guid.NewGuid().ToString("N")[..8];
        }));
        await using var holder = dataSource.CreateSession();
        await using var tx = await holder.BeginTransactionAsync(cancellationToken: Ct);
        await using var waiter = dataSource.CreateSession();

        var ex = await Assert.ThrowsAsync<VelQueryTimeoutException>(() => waiter.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));

        Assert.IsAssignableFrom<NpgsqlException>(ex.InnerException);
    }

    [Fact]
    public async Task Server_statement_timeout_is_reported_as_timeout()
    {
        await using var dataSource = VelQueryPostgreSql.CreateDataSource(Fixture.ConnectionStringWith(b =>
        {
            b.Options = "-c statement_timeout=200";
            b.ApplicationName = "VelQuery.It.stmt-timeout";
        }));
        await using var session = dataSource.CreateSession();

        var ex = await Assert.ThrowsAsync<VelQueryTimeoutException>(() => session.ExecuteAsync("SELECT pg_sleep(5)", cancellationToken: Ct));

        Assert.Equal(PostgresErrorCodes.QueryCanceled, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task Exception_messages_never_echo_parameter_or_row_values()
    {
        const string canary = "CANARY-7f3e-secret";
        await using var session = Session();

        // PostgreSQL's own message echoes the value ("invalid input syntax for type integer: ..."); VelQuery's must not.
        var provider = await Assert.ThrowsAsync<VelQueryProviderException>(() =>
            session.ExecuteScalarAsync<int>("SELECT CAST(@V AS int)", new QueryParameters().Add("V", canary), Ct));
        Assert.Contains(canary, provider.InnerException!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(canary, provider.Message, StringComparison.Ordinal);

        var mapping = await Assert.ThrowsAsync<VelQueryMappingException>(() =>
            session.QueryAsync<IdName>("SELECT @V AS id, 'x' AS name", new QueryParameters().Add("V", canary), Ct));
        Assert.DoesNotContain(canary, mapping.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_statement_inside_session_transaction_leaves_the_rollback_to_the_scope()
    {
        var table = await CreateTableAsync("id int PRIMARY KEY");
        await using var session = Session();
        await using (var tx = await session.BeginTransactionAsync(cancellationToken: Ct))
        {
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1)", cancellationToken: Ct);
            await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteAsync($"INSERT INTO {table} VALUES (1)", cancellationToken: Ct));

            // PostgreSQL aborts the whole transaction after an error (25P02) until it is rolled back; VelQuery does
            // not hide that or roll back on its own.
            var aborted = await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
            Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(aborted.InnerException).SqlState);
        }

        Assert.Equal(0L, await session.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: Ct));
    }
}
