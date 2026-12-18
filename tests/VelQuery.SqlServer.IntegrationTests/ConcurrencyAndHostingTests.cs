using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace VelQuery.SqlServer.IntegrationTests;

/// <summary>
/// Concurrent load against a capped pool (PRD §18 "Concurrency", VQ-NFR-009) and dependency-injection hosting:
/// singleton data sources, scoped sessions, keyed registrations for several databases and factory registrations.
/// </summary>
public sealed class ConcurrencyAndHostingTests(SqlServerFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Concurrent_clients_on_a_capped_pool_all_succeed_with_mixed_faults_and_no_leaks()
    {
        const int clients = 64;
        const int operationsPerClient = 20;
        await using var dataSource = IsolatedPoolDataSource(8, "load", connectTimeoutSeconds: 30);
        var completed = 0;

        await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
        {
            for (var i = 0; i < operationsPerClient; i++)
            {
                await using var session = dataSource.CreateSession();
                switch ((client + i) % 5)
                {
                    case 0:
                        Assert.Equal(client, await session.ExecuteScalarAsync<int>("SELECT @C", new QueryParameters().Add("C", client), Ct));
                        break;
                    case 1:
                        Assert.Equal(10, (await session.QueryAsync<IdName>("SELECT Id, Name FROM dbo.Rows100 WHERE Id <= 10", cancellationToken: Ct)).Count);
                        break;
                    case 2:
                        await foreach (var _ in session.StreamAsync<long>("SELECT Id FROM dbo.Rows100k", cancellationToken: Ct))
                        {
                            break;
                        }

                        break;
                    case 3:
                        await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteAsync("SELECT * FROM dbo.NoSuchTable", cancellationToken: Ct));
                        break;
                    default:
                        await using (var tx = await session.BeginTransactionAsync(cancellationToken: Ct))
                        {
                            Assert.Equal(100, await session.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Rows100", cancellationToken: Ct));
                        }

                        break;
                }

                Interlocked.Increment(ref completed);
            }
        }, Ct)));

        Assert.Equal(clients * operationsPerClient, completed);

        // Every pooled connection is idle again: eight concurrent transactions get a connection each.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var session = dataSource.CreateSession();
            await using var tx = await session.BeginTransactionAsync(cancellationToken: Ct);
            Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
        }));
    }

    [Fact]
    public async Task Dependency_injection_registers_a_singleton_data_source_and_scoped_sessions()
    {
        var services = new ServiceCollection();
        services.AddVelQuerySqlServer(Fixture.ConnectionString, o => o.DefaultTimeout = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var dataSource = provider.GetRequiredService<VelQueryDataSource>();
        Assert.Same(dataSource, provider.GetRequiredService<VelQueryDataSource>());
        Assert.Same(SqlServerProvider.Instance, dataSource.Provider);

        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IVelQuerySession>();
        Assert.Same(session, scope.ServiceProvider.GetRequiredService<IVelQuerySession>());
        Assert.Equal(3, await session.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Victims", cancellationToken: Ct));
    }

    [Fact]
    public async Task Keyed_registrations_keep_several_databases_apart()
    {
        var services = new ServiceCollection();
        services.AddKeyedVelQuerySqlServer("orders", Fixture.ConnectionStringWith(b => b.ApplicationName = "orders"));
        services.AddKeyedVelQuerySqlServer("reporting", (_, _) => VelQuerySqlServer.CreateDataSource(Fixture.ConnectionStringWith(b => b.ApplicationName = "reporting")));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();
        var orders = scope.ServiceProvider.GetRequiredKeyedService<IVelQuerySession>("orders");
        var reporting = scope.ServiceProvider.GetRequiredKeyedService<IVelQuerySession>("reporting");

        Assert.Equal("orders", await orders.ExecuteScalarAsync<string>("SELECT APP_NAME()", cancellationToken: Ct));
        Assert.Equal("reporting", await reporting.ExecuteScalarAsync<string>("SELECT APP_NAME()", cancellationToken: Ct));
        Assert.Null(provider.GetService<VelQueryDataSource>());
    }

    [Fact]
    public async Task Factory_registration_can_configure_connections_from_the_container()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConnectionTag("factory-registered"));
        services.AddVelQuerySqlServer(sp =>
        {
            var tag = sp.GetRequiredService<ConnectionTag>();
            return VelQuerySqlServer.CreateDataSource(
                Fixture.ConnectionStringWith(b => b.ApplicationName = tag.Name),
                connection => connection.RetryLogicProvider = SqlConfigurableRetryFactory.CreateNoneRetryProvider());
        });

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IVelQuerySession>();

        Assert.Equal("factory-registered", await session.ExecuteScalarAsync<string>("SELECT APP_NAME()", cancellationToken: Ct));
    }

    private sealed record ConnectionTag(string Name);
}
