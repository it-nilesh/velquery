using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

public sealed record OrderLine(long OrderId, string CustomerName, DateTimeOffset PlacedAt, decimal? TotalAmount);

[VelQuerySql("pg.order-lines", "SELECT order_id, customer_name, placed_at, total_amount FROM order_lines ORDER BY order_id")]
public static partial class PgOrderLines
{
    public static partial Task<IReadOnlyList<OrderLine>> ExecuteAsync(IVelQuerySession session, CancellationToken cancellationToken = default);
}

[VelQuerySql("pg.order-lines-ambiguous", "SELECT order_id, customer_name, customer_name AS customername, placed_at, total_amount FROM order_lines")]
public static partial class PgOrderLinesAmbiguous
{
    public static partial Task<IReadOnlyList<OrderLine>> ExecuteAsync(IVelQuerySession session, CancellationToken cancellationToken = default);
}

/// <summary>
/// snake_case columns map to PascalCase members on both mapping paths (ADR-0004: names match ignoring case and
/// underscores), and two columns that name one member stay an error.
/// </summary>
public sealed class SnakeCaseMappingTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    private static readonly OrderLine[] s_expected =
    [
        new(1, "alice", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), 12.50m),
        new(2, "bob", new DateTimeOffset(2026, 12, 2, 11, 30, 0, TimeSpan.Zero), null),
    ];

    [Fact]
    public async Task Generated_contract_maps_snake_case_columns()
    {
        await using var session = Session(new VelQueryOptions());

        Assert.Equal(s_expected, await PgOrderLines.ExecuteAsync(session, Ct));
    }

    [Fact]
    public async Task Reflection_fallback_maps_snake_case_columns()
    {
        await using var session = Session();

        var rows = await session.QueryAsync<OrderLine>("SELECT order_id, customer_name, placed_at, total_amount FROM order_lines ORDER BY order_id", null, Ct);

        Assert.Equal(s_expected, rows);
    }

    [Fact]
    public async Task Two_columns_naming_one_member_are_rejected_on_both_paths()
    {
        await using var session = Session();

        var generated = await Assert.ThrowsAsync<VelQueryMappingException>(() => PgOrderLinesAmbiguous.ExecuteAsync(session, Ct));
        var reflection = await Assert.ThrowsAsync<VelQueryMappingException>(() =>
            session.QueryAsync<OrderLine>("SELECT order_id, customer_name, customer_name AS customername, placed_at, total_amount FROM order_lines", null, Ct));

        Assert.Equal("CustomerName", generated.Column);
        Assert.Equal("CustomerName", reflection.Column);
    }
}
