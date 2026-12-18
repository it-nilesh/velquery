using System;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using VelQuery.Parameters;
using VelQuery.Providers;

namespace VelQuery.SqlServer;

/// <summary>SQL Server dialect and Microsoft.Data.SqlClient behavior.</summary>
public sealed class SqlServerProvider : IVelQueryProvider
{
    /// <summary>Largest non-MAX <c>nvarchar</c> length.</summary>
    public const int MaxUnicodeLength = 4000;

    /// <summary>Largest non-MAX <c>varchar</c>/<c>varbinary</c> length.</summary>
    public const int MaxNonUnicodeLength = 8000;

    private const int TimeoutExpiredNumber = -2;

    // Severity 20-25 errors terminate the connection; the operation can only succeed on a new one.
    private const byte FatalSeverity = 20;

    /// <summary>Shared instance.</summary>
    public static SqlServerProvider Instance { get; } = new();

    /// <inheritdoc />
    public string DialectId => "sqlserver";

    /// <inheritdoc />
    public ProviderCapabilities Capabilities =>
        ProviderCapabilities.MultipleResults | ProviderCapabilities.StoredProcedures | ProviderCapabilities.OutputParameters | ProviderCapabilities.Batches;

    /// <inheritdoc />
    public string FormatParameterName(string name) => "@" + name;

    /// <summary>
    /// Applies the native <see cref="SqlDbType"/> when supplied. When no size is declared for strings or binary
    /// values, uses a fixed size bucket (4000/8000 or MAX) rather than the value's length so that repeated executions
    /// share one cached plan (PRD §9.4).
    /// </summary>
    public void ConfigureParameter(DbParameter parameter, in ParameterSpec spec, object? value)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (parameter is not SqlParameter sql)
        {
            return;
        }

        if (value is SqlTableValue table)
        {
            // Table-valued parameter: streamed records, or null for an empty table.
            sql.SqlDbType = SqlDbType.Structured;
            sql.TypeName = table.TypeName;
            sql.Value = table.Records;
            return;
        }

        if (spec.ProviderDbType is { } native)
        {
            sql.SqlDbType = (SqlDbType)native;
        }

        if (spec.Size is not null)
        {
            return;
        }

        switch (value)
        {
            case string s when spec.DbType is null or DbType.String or DbType.StringFixedLength:
                sql.Size = s.Length <= MaxUnicodeLength ? MaxUnicodeLength : -1;
                break;
            case string s when spec.DbType is DbType.AnsiString or DbType.AnsiStringFixedLength:
                sql.Size = s.Length <= MaxNonUnicodeLength ? MaxNonUnicodeLength : -1;
                break;
            case byte[] b:
                sql.Size = b.Length <= MaxNonUnicodeLength ? MaxNonUnicodeLength : -1;
                break;
            case null when spec.DbType is DbType.String or DbType.AnsiString or DbType.Binary:
                sql.Size = spec.DbType == DbType.String ? MaxUnicodeLength : MaxNonUnicodeLength;
                break;
        }
    }

    /// <inheritdoc />
    public string QuoteIdentifier(ReadOnlySpan<char> validatedIdentifier)
    {
        if (validatedIdentifier.IsEmpty || validatedIdentifier.Length > 128)
        {
            throw new ArgumentException("SQL Server identifiers must be 1-128 characters.", nameof(validatedIdentifier));
        }

        return "[" + validatedIdentifier.ToString().Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <inheritdoc />
    public ProviderErrorKind Classify(Exception exception)
        => exception is SqlException { Number: TimeoutExpiredNumber } ? ProviderErrorKind.Timeout : ProviderErrorKind.Other;

    /// <summary>
    /// True when any error in the <see cref="SqlException"/> has a number that SQL Server or Azure SQL documents as
    /// transient (deadlock victim, lock request timeout, broken or refused connections, database unavailable, failover,
    /// throttling and resource limits), or the connection was closed by a fatal error (severity 20 and above, which
    /// includes a session killed by an administrator). Constraint, syntax and permission errors are never transient.
    /// </summary>
    public bool IsTransient(Exception exception)
    {
        if (exception is not SqlException sql)
        {
            return false;
        }

        foreach (SqlError error in sql.Errors)
        {
            if (error.Class >= FatalSeverity || IsTransientNumber(error.Number))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTransientNumber(int number) => number switch
    {
        // Command timeout; deadlock victim; lock request timeout; lock resources exhausted.
        TimeoutExpiredNumber or 1205 or 1222 or 1204 => true,
        // Connection-level: transport errors, broken or refused connections, login during recovery or failover.
        20 or 64 or 121 or 233 or 997 or 4060 or 4221 or 10053 or 10054 or 10060 or 10928 or 10929 or 10936 or 11001 => true,
        // Azure SQL: database unavailable, service busy, failover in progress, resource governance and throttling.
        40143 or 40197 or 40501 or 40540 or 40613 or 41301 or 41302 or 41305 or 41325 or 41839 or 42108 or 42109
            or 49918 or 49919 or 49920 => true,
        _ => false,
    };
}
