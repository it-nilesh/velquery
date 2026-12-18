using System;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace VelQuery.SqlServer;

/// <summary>Factory and dependency-injection helpers for SQL Server.</summary>
public static class VelQuerySqlServer
{
    /// <summary>
    /// Creates a data source over a SqlClient <see cref="DbDataSource"/> built from
    /// <paramref name="connectionString"/>. Connections come from SqlClient's pool; VelQuery adds no pooling.
    /// Disposing the returned data source disposes the SqlClient data source.
    /// </summary>
    public static VelQueryDataSource CreateDataSource(string connectionString, VelQueryOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var dataSource = SqlClientFactory.Instance.CreateDataSource(connectionString);
        return new VelQueryDataSource(SqlServerProvider.Instance, new DataSourceConnectionFactory(dataSource, ownsDataSource: true), options);
    }

    /// <summary>
    /// Creates a data source whose connections are configured by <paramref name="configureConnection"/> before they
    /// open: for example <see cref="SqlConnection.AccessTokenCallback"/> for Microsoft Entra ID tokens,
    /// <see cref="SqlConnection.Credential"/> for a <see cref="SqlCredential"/>, or
    /// <see cref="SqlConnection.RetryLogicProvider"/>. The callback runs once per connection VelQuery opens, so it must
    /// be fast and thread-safe, and must not open the connection. Connections still come from SqlClient's pool.
    /// </summary>
    public static VelQueryDataSource CreateDataSource(string connectionString, Action<SqlConnection> configureConnection, VelQueryOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(configureConnection);
        return new VelQueryDataSource(SqlServerProvider.Instance, new SqlServerConnectionFactory(connectionString, configureConnection), options);
    }

    /// <summary>
    /// Creates a data source over an application-owned SqlClient <see cref="DbDataSource"/>. VelQuery disposes it only
    /// when <paramref name="ownsDataSource"/> is true.
    /// </summary>
    public static VelQueryDataSource CreateDataSource(DbDataSource dataSource, bool ownsDataSource = false, VelQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return new VelQueryDataSource(SqlServerProvider.Instance, new DataSourceConnectionFactory(dataSource, ownsDataSource), options);
    }

    /// <summary>
    /// Registers a singleton <see cref="VelQueryDataSource"/> for SQL Server and a scoped <see cref="IVelQuerySession"/>.
    /// The container disposes the data source, and with it SqlClient's data source, when it is disposed.
    /// </summary>
    public static IServiceCollection AddVelQuerySqlServer(this IServiceCollection services, string connectionString, Action<VelQueryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var options = BuildOptions(configure);
        return services.AddVelQuerySqlServer(_ => CreateDataSource(connectionString, options));
    }

    /// <summary>
    /// Registers a singleton <see cref="VelQueryDataSource"/> built by <paramref name="dataSourceFactory"/> (for example
    /// one that sets an Entra ID token callback from a credential registered in the container) and a scoped
    /// <see cref="IVelQuerySession"/>. Existing registrations are kept.
    /// </summary>
    public static IServiceCollection AddVelQuerySqlServer(this IServiceCollection services, Func<IServiceProvider, VelQueryDataSource> dataSourceFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        services.TryAddSingleton(dataSourceFactory);
        services.TryAddScoped<IVelQuerySession>(sp => sp.GetRequiredService<VelQueryDataSource>().CreateSession());
        return services;
    }

    /// <summary>
    /// Registers a keyed singleton <see cref="VelQueryDataSource"/> and a keyed scoped <see cref="IVelQuerySession"/>
    /// under <paramref name="serviceKey"/>, so one application can use several databases. Resolve them with
    /// <c>[FromKeyedServices(key)]</c> or <c>GetRequiredKeyedService</c>.
    /// </summary>
    public static IServiceCollection AddKeyedVelQuerySqlServer(this IServiceCollection services, object serviceKey, string connectionString, Action<VelQueryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var options = BuildOptions(configure);
        return services.AddKeyedVelQuerySqlServer(serviceKey, (_, _) => CreateDataSource(connectionString, options));
    }

    /// <summary>
    /// Registers a keyed singleton <see cref="VelQueryDataSource"/> built by <paramref name="dataSourceFactory"/> and a
    /// keyed scoped <see cref="IVelQuerySession"/> under <paramref name="serviceKey"/>.
    /// </summary>
    public static IServiceCollection AddKeyedVelQuerySqlServer(this IServiceCollection services, object serviceKey, Func<IServiceProvider, object?, VelQueryDataSource> dataSourceFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        services.TryAddKeyedSingleton(serviceKey, dataSourceFactory);
        services.TryAddKeyedScoped<IVelQuerySession>(serviceKey, (sp, key) => sp.GetRequiredKeyedService<VelQueryDataSource>(key).CreateSession());
        return services;
    }

    // Options are built once at registration so every resolution shares the same immutable configuration.
    private static VelQueryOptions BuildOptions(Action<VelQueryOptions>? configure)
    {
        var options = new VelQueryOptions();
        configure?.Invoke(options);
        return options;
    }
}
