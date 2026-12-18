using System;
using System.Collections.Generic;

namespace VelQuery.Mapping;

/// <summary>
/// The column-to-member name rule shared by generated mappers, the reflection fallback and the build-time schema
/// checks (ADR-0004): names match when they are equal ignoring case and underscores, so <c>created_at</c>,
/// <c>CreatedAt</c> and <c>CREATEDAT</c> all name the same member. The rule is fixed, not configurable, so build-time
/// diagnostics and runtime mapping can never disagree. Two result columns that match one member are rejected as
/// ambiguous, as before.
/// </summary>
public static class ColumnNames
{
    /// <summary>Comparer implementing <see cref="Matches"/>, for dictionaries keyed by column name.</summary>
    public static IEqualityComparer<string> Comparer { get; } = new NameComparer();

    /// <summary>True when <paramref name="column"/> names <paramref name="member"/> under the shared rule. Allocation-free.</summary>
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

    private sealed class NameComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => Matches(x, y);

        public int GetHashCode(string obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            var hash = new HashCode();
            foreach (var c in obj)
            {
                if (c != '_')
                {
                    hash.Add(char.ToUpperInvariant(c));
                }
            }

            return hash.ToHashCode();
        }
    }
}
