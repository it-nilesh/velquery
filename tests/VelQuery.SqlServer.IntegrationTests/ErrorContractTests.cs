using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Xunit;

namespace VelQuery.SqlServer.IntegrationTests;

/// <summary>
/// PRD §13 failure modes on SQL Server: transient classification for the caller's retry policy (VelQuery never
/// retries), deadlocks, sessions killed mid-stream, pool exhaustion, encrypted connections, per-connection
/// configuration and messages that never echo values (VQ-SEC-003).
/// </summary>
public sealed class ErrorContractTests(SqlServerFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Constraint_violation_is_a_non_transient_provider_error_with_its_number()
    {
        await using var session = Session();

        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteAsync("INSERT dbo.Victims VALUES (1, N'dup')", cancellationToken: Ct));

        Assert.Equal(2627, Assert.IsType<SqlException>(ex.InnerException).Number);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Deadlock_victim_is_transient_and_the_other_transaction_completes()
    {
        var table = await CreateTableAsync("Id int NOT NULL PRIMARY KEY, V int NOT NULL");
        await using (var seed = Session())
        {
            await seed.ExecuteAsync($"INSERT {table} VALUES (1, 0), (2, 0)", cancellationToken: Ct);
        }

        using var bothLocked = new Barrier(2);
        var results = await Task.WhenAll(LockInOrderAsync(1, 2), LockInOrderAsync(2, 1));

        var victim = Assert.Single(results, r => r is not null);
        Assert.Equal(1205, Assert.IsType<SqlException>(victim!.InnerException).Number);
        Assert.True(victim.IsTransient);

        async Task<VelQueryProviderException?> LockInOrderAsync(int firstId, int secondId)
        {
            await using var session = Session();
            await using var tx = await session.BeginTransactionAsync(cancellationToken: Ct);
            await session.ExecuteAsync($"UPDATE {table} SET V = V + 1 WHERE Id = {firstId}", cancellationToken: Ct);
            await Task.Run(() => bothLocked.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
            try
            {
                await session.ExecuteAsync($"UPDATE {table} SET V = V + 1 WHERE Id = {secondId}", cancellationToken: Ct);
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
    public async Task Session_killed_mid_stream_keeps_yielded_rows_fails_the_enumeration_and_the_pool_recovers()
    {
        var tag = "VelQuery.It.kill." + Guid.NewGuid().ToString("N")[..8];
        await using var dataSource = VelQuerySqlServer.CreateDataSource(Fixture.ConnectionStringWith(b =>
        {
            b.MaxPoolSize = 1;
            b.ConnectTimeout = 5;
            b.ApplicationName = tag;
        }));
        await using var session = dataSource.CreateSession();

        var seen = 0;
        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(async () =>
        {
            // Rows are produced one per 10 ms, so the KILL lands while the statement is still running.
            const string slow = """
                DECLARE @i int = 1;
                WHILE @i <= 1000 BEGIN SELECT @i AS N; WAITFOR DELAY '00:00:00.010'; SET @i += 1; END
                """;
            await using var multi = await session.QueryMultipleAsync(slow, new QueryParameters(), Ct);
            while (true)
            {
                _ = await multi.ReadSingleAsync<int>(Ct);
                if (++seen == 5)
                {
                    await using var admin = Session();
                    var spid = await admin.ExecuteScalarAsync<short>(
                        "SELECT TOP (1) session_id FROM sys.dm_exec_sessions WHERE program_name = @Tag AND session_id <> @@SPID",
                        new QueryParameters().Add("Tag", tag), Ct);
                    await admin.ExecuteAsync($"KILL {spid}", cancellationToken: Ct);
                }
            }
        });

        Assert.InRange(seen, 5, 999);
        Assert.True(ex.IsTransient, $"{((SqlException)ex.InnerException!).Number}/{((SqlException)ex.InnerException).Class}: expected a transient connection failure");

        // The broken connection is discarded, not handed back by the pool.
        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Pool_exhaustion_respects_the_provider_timeout_and_returns_the_driver_error()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "exhaust", connectTimeoutSeconds: 1);
        await using var holder = dataSource.CreateSession();
        await using var tx = await holder.BeginTransactionAsync(cancellationToken: Ct);
        await using var waiter = dataSource.CreateSession();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // SqlClient reports pool exhaustion as InvalidOperationException (not a SqlException), which VelQuery passes
        // through unchanged rather than guessing from the message text.
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiter.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"pool wait took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task Exception_messages_never_echo_parameter_values()
    {
        const string canary = "CANARY-7f3e-secret";
        await using var session = Session();

        // SQL Server's own message echoes the value ("Conversion failed when converting ... 'CANARY...'"); VelQuery's must not.
        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(() =>
            session.ExecuteScalarAsync<int>("SELECT CAST(@V AS int)", new QueryParameters().Add("V", canary), Ct));

        Assert.Contains(canary, ex.InnerException!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(canary, ex.Message, StringComparison.Ordinal);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Encrypted_connections_work_end_to_end()
    {
        await using var dataSource = VelQuerySqlServer.CreateDataSource(Fixture.ConnectionStringWith(b =>
        {
            b.Encrypt = SqlConnectionEncryptOption.Mandatory;
            b.TrustServerCertificate = true; // the container's certificate is self-signed
        }));
        await using var session = dataSource.CreateSession();

        Assert.Equal("TRUE", await session.ExecuteScalarAsync<string>("SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID", cancellationToken: Ct));
    }

    [Fact]
    public async Task Per_connection_configuration_runs_before_each_open_and_failures_release_the_connection()
    {
        var configured = 0;
        var builder = new SqlConnectionStringBuilder(Fixture.ConnectionString);
        var password = new System.Security.SecureString();
        foreach (var c in builder.Password)
        {
            password.AppendChar(c);
        }

        password.MakeReadOnly();
        var credential = new SqlCredential(builder.UserID, password);
        builder.Remove("User ID");
        builder.Remove("Password");

        await using (var dataSource = VelQuerySqlServer.CreateDataSource(builder.ConnectionString, connection =>
        {
            Interlocked.Increment(ref configured);
            connection.Credential = credential;
        }))
        {
            await using var session = dataSource.CreateSession();
            Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
            Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
            await using (var tx = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct))
            {
                Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
            }
        }

        Assert.Equal(3, configured);

        // A rejected login is a provider error, not transient, and the half-built connection is disposed.
        var wrong = new System.Security.SecureString();
        wrong.AppendChar('x');
        wrong.MakeReadOnly();
        await using var bad = VelQuerySqlServer.CreateDataSource(builder.ConnectionString, connection => connection.Credential = new SqlCredential(credential.UserId, wrong));
        await using var badSession = bad.CreateSession();
        var ex = await Assert.ThrowsAsync<VelQueryProviderException>(() => badSession.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
        Assert.Equal(18456, Assert.IsType<SqlException>(ex.InnerException).Number);
        Assert.False(ex.IsTransient);
    }
}
