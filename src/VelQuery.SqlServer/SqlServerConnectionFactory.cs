using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using VelQuery.Engine;

namespace VelQuery.SqlServer;

/// <summary>
/// Opens <see cref="SqlConnection"/>s that the application configures before opening (Entra ID token callback,
/// <see cref="SqlCredential"/>, retry logic provider). SqlClient pools them by connection string and credential;
/// VelQuery adds no pooling.
/// </summary>
internal sealed class SqlServerConnectionFactory(string connectionString, Action<SqlConnection> configureConnection) : IVelQueryConnectionFactory
{
    public async ValueTask<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            configureConnection(connection);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            // The connection never reached the caller, so this is its only owner. A disposal failure must not hide
            // the open failure (PRD §6 rule 1).
            _ = await AsyncDisposal.TryDisposeAsync(connection).ConfigureAwait(false);
            throw;
        }
    }
}
