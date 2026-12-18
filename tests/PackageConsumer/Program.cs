using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VelQuery;
using VelQuery.PostgreSQL;
using VelQuery.SqlServer;

// Compiles only if the generator from the VelQuery.Core package ran: the partial methods below have no bodies.
await using var sqlServer = VelQuerySqlServer.CreateDataSource("Server=unused;Database=unused");
await using var postgres = VelQueryPostgreSql.CreateDataSource("Host=unused;Database=unused");
Console.WriteLine($"{sqlServer.Provider.DialectId} {postgres.Provider.DialectId} {typeof(OrderById).Name}");
return 0;

public sealed record Order(long Id, string Customer, decimal Total, DateTimeOffset PlacedAt);

[VelQuerySql("consumer.order-by-id", "SELECT Id, Customer, Total, PlacedAt FROM Orders WHERE Id = @Id")]
public static partial class OrderById
{
    public static partial Task<Order?> ExecuteAsync(IVelQuerySession session, long id, CancellationToken cancellationToken = default);
}

[VelQuerySql("consumer.orders-since", "SELECT Id, Customer, Total, PlacedAt FROM Orders WHERE PlacedAt >= @Since")]
public static partial class OrdersSince
{
    public static partial IAsyncEnumerable<Order> ExecuteAsync(IVelQuerySession session, DateTimeOffset since, CancellationToken cancellationToken = default);
}
