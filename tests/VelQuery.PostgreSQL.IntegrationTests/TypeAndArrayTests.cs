using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

/// <summary>
/// PostgreSQL parity types (PRD §18 "types, arrays/nulls, timestamp rules"): array parameters and columns, floating
/// point, fixed and bounded text, json, interval, enums and the limits of lossless conversion.
/// </summary>
public sealed class TypeAndArrayTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Array_parameters_bind_as_postgres_arrays_for_any()
    {
        await using var session = Session();

        var ids = await session.QueryAsync<long>("SELECT id FROM rows100 WHERE id = ANY(@Ids) ORDER BY id", new QueryParameters().Add("Ids", new long[] { 3, 1, 99, 1000 }), Ct);
        var names = await session.QueryAsync<long>("SELECT id FROM rows100 WHERE name = ANY(@Names) ORDER BY id", new QueryParameters().Add("Names", new[] { "row-5", "row-6", "' OR 1=1 --" }), Ct);
        var none = await session.QueryAsync<long>("SELECT id FROM rows100 WHERE id = ANY(@Ids)", new QueryParameters().Add("Ids", Array.Empty<long>()), Ct);

        Assert.Equal([1L, 3, 99], ids);
        Assert.Equal([5L, 6], names);
        Assert.Empty(none);
    }

    public sealed record ArrayRow(int[] Ints, string[] Texts, Guid[] Uids);

    [Fact]
    public async Task Array_columns_round_trip()
    {
        var uid = Guid.NewGuid();
        await using var session = Session();

        var row = await session.QuerySingleAsync<ArrayRow>(
            "SELECT @Ints AS ints, @Texts AS texts, @Uids AS uids",
            new QueryParameters().Add("Ints", new[] { 1, 2, 3 }).Add("Texts", new[] { "a", "💡", "" }).Add("Uids", new[] { uid }), Ct);

        Assert.Equal([1, 2, 3], row.Ints);
        Assert.Equal(["a", "💡", ""], row.Texts);
        Assert.Equal([uid], row.Uids);
    }

    public sealed record NullableElements(int?[] Values);

    [Fact]
    public async Task Array_with_null_elements_is_a_mapping_failure_naming_the_column()
    {
        await using var session = Session();

        // Npgsql cannot box int[] with NULL elements through GetValue; documented limitation with a SQL workaround.
        var ex = await Assert.ThrowsAsync<VelQueryMappingException>(() =>
            session.QuerySingleAsync<NullableElements>("SELECT ARRAY[1, NULL, 3]::int[] AS values", null, Ct));
        Assert.Equal("Values", ex.Column);

        var workaround = await session.QuerySingleAsync<ArrayRow>(
            "SELECT array_remove(ARRAY[1, NULL, 3], NULL) AS ints, ARRAY[]::text[] AS texts, ARRAY[]::uuid[] AS uids", null, Ct);
        Assert.Equal([1, 3], workaround.Ints);
    }

    public enum Status
    {
        Draft = 1,
        Live = 2,
    }

    public sealed record MiscRow(float Real, double Float8, string Fixed, string Bounded, string Json, TimeSpan Interval, Status Status, decimal MaxScale);

    [Fact]
    public async Task Floating_text_json_interval_enum_and_numeric_scale_map_without_loss()
    {
        await using var session = Session();

        var row = await session.QuerySingleAsync<MiscRow>("""
            SELECT 1.5::real AS real, 1e-300::float8 AS float8, 'ab'::char(4) AS fixed, 'bounded'::varchar(10) AS bounded,
                   '{"a": [1, 2]}'::jsonb AS json, interval '1 day 02:03:04.5' AS interval, 2::smallint AS status,
                   0.0000000000000000000000000001::numeric AS maxscale
            """, null, Ct);

        Assert.Equal(1.5f, row.Real);
        Assert.Equal(1e-300, row.Float8);
        Assert.Equal("ab  ", row.Fixed);
        Assert.Equal("bounded", row.Bounded);
        Assert.Equal("""{"a": [1, 2]}""", row.Json);
        Assert.Equal(new TimeSpan(1, 2, 3, 4, 500), row.Interval);
        Assert.Equal(Status.Live, row.Status);
        Assert.Equal(0.0000000000000000000000000001m, row.MaxScale);
    }

    [Fact]
    public async Task Values_outside_the_target_type_fail_instead_of_being_coerced()
    {
        await using var session = Session();

        // bigint beyond int: range-checked, not truncated.
        await Assert.ThrowsAsync<VelQueryMappingException>(() => session.ExecuteScalarAsync<int>("SELECT 3000000000::bigint", cancellationToken: Ct));
        // Fractional numeric into an integer target would lose data.
        await Assert.ThrowsAsync<VelQueryMappingException>(() => session.QuerySingleAsync<IdName>("SELECT 1.5::numeric AS id, 'x' AS name", null, Ct));
        // numeric beyond .NET decimal range is a driver error, never a silently rounded value.
        await Assert.ThrowsAnyAsync<Exception>(() => session.ExecuteScalarAsync<decimal>("SELECT 1e40::numeric", cancellationToken: Ct));
    }

    [Fact]
    public async Task Timestamp_rules_keep_kinds_and_instants()
    {
        await using var session = Session();
        var local = new DateTime(2026, 3, 29, 2, 30, 0, DateTimeKind.Unspecified);
        var utc = new DateTime(2026, 3, 29, 2, 30, 0, DateTimeKind.Utc);

        // Unspecified/Local DateTime is timestamp (no zone); UTC DateTime is timestamptz (an instant).
        Assert.Equal("timestamp without time zone", await session.ExecuteScalarAsync<string>("SELECT pg_typeof(@At)::text", new QueryParameters().Add("At", local), Ct));
        Assert.Equal("timestamp with time zone", await session.ExecuteScalarAsync<string>("SELECT pg_typeof(@At)::text", new QueryParameters().Add("At", utc), Ct));

        var read = await session.ExecuteScalarAsync<DateTime>("SELECT @At::timestamptz", new QueryParameters().Add("At", utc), Ct);
        Assert.Equal(DateTimeKind.Utc, read.Kind);
        Assert.Equal(utc, read);
    }

    [Fact]
    public async Task Null_parameters_of_every_inferred_type_are_bound_as_typed_nulls()
    {
        await using var session = Session();
        var parameters = new QueryParameters()
            .Add<int?>("I", null, DbType.Int32)
            .Add<string?>("S", null, DbType.String)
            .Add<Guid?>("G", null, DbType.Guid)
            .Add<DateTime?>("T", null, DbType.DateTime2)
            .Add<byte[]?>("B", null, DbType.Binary);

        Assert.Equal(5L, await session.ExecuteScalarAsync<long>(
            "SELECT (@I IS NULL)::int + (@S IS NULL)::int + (@G IS NULL)::int + (@T IS NULL)::int + (@B IS NULL)::int", parameters, Ct));
    }

    [Fact]
    public async Task Long_unicode_and_large_binary_round_trip_unchanged()
    {
        var text = string.Concat(Enumerable.Range(0, 3000).Select(i => "Ünï😀漢𝄞" + i));
        var bytes = Enumerable.Range(0, 1_000_000).Select(i => (byte)((i * 31) ^ (i >> 8))).ToArray();
        var table = await CreateTableAsync("id int PRIMARY KEY, t text NOT NULL, b bytea NOT NULL");
        await using var session = Session();

        await session.ExecuteAsync($"INSERT INTO {table} VALUES (1, @T, @B)", new QueryParameters().Add("T", text).Add("B", bytes), Ct);

        Assert.Equal(text, await session.ExecuteScalarAsync<string>($"SELECT t FROM {table}", cancellationToken: Ct));
        Assert.Equal(bytes, await session.ExecuteScalarAsync<byte[]>($"SELECT b FROM {table}", cancellationToken: Ct));
    }
}
