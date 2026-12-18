namespace VelQuery.Generators.Analysis;

/// <summary>
/// Build-time copy of <c>VelQuery.Mapping.ColumnNames.Matches</c> (the generator cannot reference the runtime
/// assembly): a column names a member when they are equal ignoring case and underscores (ADR-0004). Keep both in step;
/// <c>ColumnNamesTests</c> pins the shared cases.
/// </summary>
internal static class ColumnNameRule
{
    public static bool Matches(string? column, string? member)
    {
        if (column is null || member is null)
        {
            return column is null && member is null;
        }

        var i = 0;
        var j = 0;
        while (true)
        {
            while (i < column.Length && column[i] == '_')
            {
                i++;
            }

            while (j < member.Length && member[j] == '_')
            {
                j++;
            }

            if (i == column.Length || j == member.Length)
            {
                return i == column.Length && j == member.Length;
            }

            if (column[i] != member[j] && char.ToUpperInvariant(column[i]) != char.ToUpperInvariant(member[j]))
            {
                return false;
            }

            i++;
            j++;
        }
    }
}
