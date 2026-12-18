using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace VelQuery.PostgreSQL.IntegrationTests;

/// <summary>
/// Concurrent load against a capped pool (PRD §18 "Concurrency", VQ-NFR-009) and dependency-injection hosting:
/// singleton data sources, scoped sessions, keyed registrations for several databases, and data source ownership.
/// </summary>
public sealed class ConcurrencyAndHostingTests(PostgreSqlFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Concurrent_clients_on_a_capped_pool_all_succeed_with_mixed_faults_and_no_leaks()
    {
        const int clients = 64;
        const int operationsPerClient = 20;
        await using var dataSource = IsolatedPoolDataSource(maxPoolSize: 8, poolTag: "load");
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
                        Assert.Equal(10, (await session.QueryAsync<IdName>("SELECT id, name FROM rows100 WHERE id <= 10", null, Ct)).Count);
                        break;
                    case 2:
                        await foreach (var _ in session.StreamAsync<long>("SELECT id FROM rows100k", null, Ct))
                        {
                            break;
                        }

                        break;
                    case 3:
                        await Assert.ThrowsAsync<VelQueryProviderException>(() => session.ExecuteAsync("SELECT * FROM no_such_table", cancellationToken: Ct));
                        break;
                    default:
                        await using (var tx = await session.BeginTransactionAsync(cancellationToken: Ct))
                        {
                            Assert.Equal(100L, await session.ExecuteScalarAsync<long>("SELECT count(*) FROM rows100", cancellationToken: Ct));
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
        services.AddVelQueryPostgreSql(Fixture.ConnectionString, o => o.DefaultTimeout = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var dataSource = provider.GetRequiredService<VelQueryDataSource>();
        Assert.Same(dataSource, provider.GetRequiredService<VelQueryDataSource>());
        Assert.Same(PostgreSqlProvider.Instance, dataSource.Provider);

        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IVelQuerySession>();
        Assert.Same(session, scope.ServiceProvider.GetRequiredService<IVelQuerySession>());
        Assert.Equal(2L, await session.ExecuteScalarAsync<long>("SELECT count(*) FROM victims", cancellationToken: Ct));
    }

    [Fact]
    public async Task Keyed_registrations_keep_several_databases_apart()
    {
        var services = new ServiceCollection();
        services.AddKeyedVelQueryPostgreSql("orders", Fixture.ConnectionStringWith(b => b.ApplicationName = "orders"));
        services.AddKeyedVelQueryPostgreSql("reporting", Fixture.ConnectionStringWith(b => b.ApplicationName = "reporting"));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();
        var orders = scope.ServiceProvider.GetRequiredKeyedService<IVelQuerySession>("orders");
        var reporting = scope.ServiceProvider.GetRequiredKeyedService<IVelQuerySession>("reporting");

        Assert.NotSame(provider.GetRequiredKeyedService<VelQueryDataSource>("orders"), provider.GetRequiredKeyedService<VelQueryDataSource>("reporting"));
        Assert.Equal("orders", await orders.ExecuteScalarAsync<string>("SELECT current_setting('application_name')", cancellationToken: Ct));
        Assert.Equal("reporting", await reporting.ExecuteScalarAsync<string>("SELECT current_setting('application_name')", cancellationToken: Ct));
        Assert.Null(provider.GetService<VelQueryDataSource>());
    }

    [Fact]
    public async Task A_container_owned_npgsql_data_source_is_shared_and_not_disposed_by_velquery()
    {
        await using var npgsql = NpgsqlDataSource.Create(Fixture.ConnectionString);
        var services = new ServiceCollection();
        services.AddSingleton(npgsql);
        services.AddVelQueryPostgreSql(sp => VelQueryPostgreSql.CreateDataSource(sp.GetRequiredService<NpgsqlDataSource>()));

        await using (var provider = services.BuildServiceProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<IVelQuerySession>();
            Assert.Equal(1, await session.ExecuteScalarAsync<int>("SELECT 1", cancellationToken: Ct));
        }

        // The container disposed VelQuery's data source; the Npgsql data source stays usable for its owner.
        await using var connection = await npgsql.OpenConnectionAsync(Ct);
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }
}
