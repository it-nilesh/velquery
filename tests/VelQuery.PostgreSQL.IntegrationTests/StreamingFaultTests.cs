using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

/// <summary>
/// PRD §18.1 adversarial streaming cases on PostgreSQL: every owned handle is released after consumer and mapper
/// failures, cancellation at each stage, and early disposal. Pools of one connection make any leak a pool timeout.
/// </summary>
public sealed class StreamingFaultTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    private const string Huge = "SELECT id, name FROM rows100k ORDER BY id";

    [Fact]
    public async Task Consumer_exception_mid_stream_releases_the_connection()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "consumer-throw");
        await using var session = dataSource.CreateSession();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var row in session.StreamAsync<IdName>(Huge, null, Ct))
            {
                if (row.Id == 37)
                {
                    throw new InvalidOperationException("consumer failure");
                }
            }
        });

        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    public sealed record IdCategory(long Id, int Category);

    [Fact]
    public async Task Mapper_failure_on_row_37_releases_the_connection()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "mapper-throw");
        await using var session = dataSource.CreateSession();

        var seen = 0;
        var ex = await Assert.ThrowsAsync<VelQueryMappingException>(async () =>
        {
            await foreach (var _ in session.StreamAsync<IdCategory>(
                "SELECT id, CASE WHEN id = 37 THEN NULL ELSE 1 END AS category FROM rows100k WHERE id <= 1000 ORDER BY id", null, Ct))
            {
                seen++;
            }
        });

        Assert.Equal(36, seen);
        Assert.Equal("Category", ex.Column);
        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Cancellation_between_rows_stops_enumeration_and_releases_the_connection()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "read-cancel");
        await using var session = dataSource.CreateSession();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = 0;
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in session.StreamAsync<IdName>(Huge, null, cts.Token))
            {
                if (++seen == 10)
                {
                    await cts.CancelAsync();
                }
            }
        });

        Assert.True(seen < PostgreSqlFixture.LargeRowCount, "cancellation did not stop the stream");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {stopwatch.Elapsed}");
        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_the_first_row_stops_the_server_statement()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "first-row-cancel");
        await using var session = dataSource.CreateSession();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in session.StreamAsync<long>("SELECT n FROM generate_series(1, 10) n, pg_sleep(10)", null, cts.Token))
            {
            }
        });

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {stopwatch.Elapsed}");
        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Cancellation_during_connection_open_releases_nothing_and_throws_cancellation()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "open-cancel");
        await using var holder = dataSource.CreateSession();

        // Hold the only pooled connection inside a transaction so the next open must wait on the pool.
        await using (var tx = await holder.BeginTransactionAsync(cancellationToken: Ct))
        {
            await using var waiter = dataSource.CreateSession();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));
            var stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: cts.Token));
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"open cancellation took {stopwatch.Elapsed}");
        }

        await using var after = dataSource.CreateSession();
        Assert.Equal(1, await after.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Disposing_a_multi_reader_before_all_results_releases_the_connection()
    {
        await using var dataSource = IsolatedPoolDataSource(1, "multi-dispose");
        await using var session = dataSource.CreateSession();
        await using (var multi = await session.QueryMultipleAsync("SELECT id, name FROM rows100 WHERE id = 1; SELECT id FROM rows100k", new QueryParameters(), Ct))
        {
            Assert.Equal(new IdName(1, "row-1"), await multi.ReadSingleAsync<IdName>(Ct));
        }

        Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    [Fact]
    public async Task Retained_memory_does_not_scale_with_row_count()
    {
        await using var session = Session();
        long atStart = 0;
        long atEnd = 0;
        var count = 0;
        await foreach (var _ in session.StreamAsync<IdPayload>("SELECT id, name, payload FROM rows100k ORDER BY id", null, Ct))
        {
            count++;
            if (count == 1_000)
            {
                atStart = RetainedBytes();
            }
            else if (count == 99_000)
            {
                atEnd = RetainedBytes();
            }
        }

        Assert.Equal(PostgreSqlFixture.LargeRowCount, count);

        // Each row is ~400 bytes once materialized, so buffering 98k rows would retain ~40 MB. Streaming must not.
        var growth = atEnd - atStart;
        Assert.True(growth < 8 * 1024 * 1024, $"retained heap grew by {growth:N0} bytes while streaming");

        static long RetainedBytes()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: true);
        }
    }

    [Fact]
    public async Task Pinned_session_rejects_overlapping_operations()
    {
        await using var connection = new Npgsql.NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var session = Fixture.CreateDataSource().CreateSession(connection);
        await using var enumerator = session.StreamAsync<long>("SELECT id FROM rows100 ORDER BY id", null, Ct).GetAsyncEnumerator(Ct);
        Assert.True(await enumerator.MoveNextAsync());

        await Assert.ThrowsAsync<VelQueryValidationException>(() => session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
    }

    public sealed record IdPayload(long Id, string Name, string Payload);
}
