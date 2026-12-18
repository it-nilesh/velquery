using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace VelQuery.PostgreSQL;

/// <summary>Factory and dependency-injection helpers for PostgreSQL.</summary>
public static class VelQueryPostgreSql
{
    /// <summary>
    /// Creates a data source over an <see cref="NpgsqlDataSource"/> built from <paramref name="connectionString"/>.
    /// Connections come from Npgsql's pool; VelQuery adds no pooling. Disposing the returned data source disposes the
    /// Npgsql data source.
    /// </summary>
    public static VelQueryDataSource CreateDataSource(string connectionString, VelQueryOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return CreateDataSource(NpgsqlDataSource.Create(connectionString), ownsDataSource: true, options);
    }

    /// <summary>
    /// Creates a data source over an application-configured <see cref="NpgsqlDataSource"/> (for example one built
    /// with <see cref="NpgsqlSlimDataSourceBuilder"/> for Native AOT, or with type mappings registered).
    /// </summary>
    public static VelQueryDataSource CreateDataSource(NpgsqlDataSource dataSource, bool ownsDataSource = false, VelQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return new VelQueryDataSource(PostgreSqlProvider.Instance, new DataSourceConnectionFactory(dataSource, ownsDataSource), options);
    }

    /// <summary>
    /// Registers a singleton <see cref="VelQueryDataSource"/> for PostgreSQL and a scoped <see cref="IVelQuerySession"/>.
    /// The container disposes the data source, and with it the Npgsql data source, when it is disposed.
    /// </summary>
    public static IServiceCollection AddVelQueryPostgreSql(this IServiceCollection services, string connectionString, Action<VelQueryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var options = BuildOptions(configure);
        return services.AddVelQueryPostgreSql(_ => CreateDataSource(connectionString, options));
    }

    /// <summary>
    /// Registers a singleton <see cref="VelQueryDataSource"/> built by <paramref name="dataSourceFactory"/> and a scoped
    /// <see cref="IVelQuerySession"/>. Use it to share an <see cref="NpgsqlDataSource"/> the container already owns
    /// (for example from <c>AddNpgsqlDataSource</c>): <c>sp =&gt; VelQueryPostgreSql.CreateDataSource(sp.GetRequiredService&lt;NpgsqlDataSource&gt;())</c>.
    /// Existing registrations are kept.
    /// </summary>
    public static IServiceCollection AddVelQueryPostgreSql(this IServiceCollection services, Func<IServiceProvider, VelQueryDataSource> dataSourceFactory)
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
    public static IServiceCollection AddKeyedVelQueryPostgreSql(this IServiceCollection services, object serviceKey, string connectionString, Action<VelQueryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var options = BuildOptions(configure);
        return services.AddKeyedVelQueryPostgreSql(serviceKey, (_, _) => CreateDataSource(connectionString, options));
    }

    /// <summary>
    /// Registers a keyed singleton <see cref="VelQueryDataSource"/> built by <paramref name="dataSourceFactory"/> and a
    /// keyed scoped <see cref="IVelQuerySession"/> under <paramref name="serviceKey"/>.
    /// </summary>
    public static IServiceCollection AddKeyedVelQueryPostgreSql(this IServiceCollection services, object serviceKey, Func<IServiceProvider, object?, VelQueryDataSource> dataSourceFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        services.TryAddKeyedSingleton(serviceKey, dataSourceFactory);
        services.TryAddKeyedScoped<IVelQuerySession>(serviceKey, (sp, key) => sp.GetRequiredKeyedService<VelQueryDataSource>(key).CreateSession());
        return services;
    }

    // Options are built once at registration so every resolution shares the same configuration.
    private static VelQueryOptions BuildOptions(Action<VelQueryOptions>? configure)
    {
        var options = new VelQueryOptions();
        configure?.Invoke(options);
        return options;
    }
}
