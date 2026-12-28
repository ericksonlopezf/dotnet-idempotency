// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Provides extension methods for <see cref="IServiceCollection"/> to register PostgreSQL idempotency persistence store.
/// </summary>
public static class PostgreSqlServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PostgreSQL implementation of <see cref="IIdempotencyStore"/> in the specified service collection.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add the store to.</param>
    /// <param name="configure">Optional configuration callback for <see cref="PostgreSqlStorageOptions"/>.</param>
    /// <returns>The same service collection instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddPostgreSqlIdempotencyStore(
        this IServiceCollection services,
        Action<PostgreSqlStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions();
        if (configure != null)
        {
            services.Configure(configure);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PostgreSqlStorageOptions>, PostgreSqlStorageOptionsValidator>());
        services.TryAddSingleton<IPostgreSqlSessionContext>(sp =>
            new PostgreSqlSessionContext(sp.GetService<IOptions<PostgreSqlStorageOptions>>()?.Value));
        services.TryAddSingleton<PostgreSqlIdempotencyStore>(sp =>
        {
            var pgOptions = sp.GetService<IOptions<PostgreSqlStorageOptions>>()?.Value ?? new PostgreSqlStorageOptions();
            var coreOptions = sp.GetService<IOptions<IdempotencyOptions>>()?.Value;
            if (configure is null && coreOptions is not null && pgOptions.CommandTimeout == TimeSpan.FromSeconds(10))
            {
                pgOptions.CommandTimeout = coreOptions.CommandTimeout;
            }

            return new PostgreSqlIdempotencyStore(
                sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
                Options.Create(pgOptions),
                sp.GetService<IPostgreSqlSessionContext>(),
                sp.GetService<IPostgreSqlSessionVariablesProvider>());
        });
        services.TryAddSingleton<IIdempotencyStore>(sp => sp.GetRequiredService<PostgreSqlIdempotencyStore>());
        services.TryAddSingleton<ITransactionalIdempotencyStore>(sp => sp.GetRequiredService<PostgreSqlIdempotencyStore>());
        return services;
    }
}
