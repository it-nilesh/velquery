using System.Collections.Generic;
using VelQuery.Mapping;
using Xunit;

namespace VelQuery.Core.UnitTests;

/// <summary>The shared column-to-member name rule (ADR-0004): equal ignoring case and underscores.</summary>
public sealed class ColumnNamesTests
{
    [Theory]
    [InlineData("created_at", "CreatedAt")]
    [InlineData("CREATED_AT", "CreatedAt")]
    [InlineData("createdat", "CreatedAt")]
    [InlineData("_id", "Id")]
    [InlineData("order__line_no", "OrderLineNo")]
    [InlineData("Id", "Id")]
    [InlineData("", "")]
    public void Names_equal_ignoring_case_and_underscores_match(string column, string member)
    {
        Assert.True(ColumnNames.Matches(column, member));
        Assert.True(ColumnNames.Comparer.Equals(column, member));
        Assert.Equal(ColumnNames.Comparer.GetHashCode(column), ColumnNames.Comparer.GetHashCode(member));
    }

    [Theory]
    [InlineData("created", "CreatedAt")]
    [InlineData("created_at_utc", "CreatedAt")]
    [InlineData("id1", "Id")]
    [InlineData("_", "Id")]
    [InlineData("name", "")]
    public void Different_names_do_not_match(string column, string member)
    {
        Assert.False(ColumnNames.Matches(column, member));
        Assert.False(ColumnNames.Comparer.Equals(column, member));
    }

    [Fact]
    public void Null_matches_only_null()
    {
        Assert.True(ColumnNames.Matches(null, null));
        Assert.False(ColumnNames.Matches(null, "Id"));
        Assert.False(ColumnNames.Matches("id", null));
    }

    [Fact]
    public void Dictionary_lookup_finds_snake_case_columns()
    {
        var columns = new Dictionary<string, int>(ColumnNames.Comparer) { ["created_at"] = 3 };

        Assert.Equal(3, columns["CreatedAt"]);
        Assert.False(columns.TryAdd("CreatedAt", 4));
    }
}
