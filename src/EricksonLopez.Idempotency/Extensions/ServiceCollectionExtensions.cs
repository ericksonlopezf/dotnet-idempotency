// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides extension methods for <see cref="IServiceCollection"/> to configure core idempotency services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers core idempotency abstractions, context accessors, serializers, fallback caches, and execution engines in the specified service collection.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add the services to.</param>
    /// <param name="configure">An optional delegate to configure <see cref="IdempotencyOptions"/>.</param>
    /// <returns>The same service collection instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddIdempotencyCore(
        this IServiceCollection services,
        Action<IdempotencyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions();
        if (configure != null)
        {
            var eagerProbe = new IdempotencyOptions();
            configure(eagerProbe);
            services.Configure(configure);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<IdempotencyOptions>, IdempotencyOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<IdempotencyOptions>>().Value);
        services.TryAddSingleton<IIdempotencyPolicy, DefaultIdempotencyPolicy>();
        services.TryAddSingleton<IIdempotencyFingerprintGenerator, IdempotencyFingerprintHasher>();
        services.TryAddSingleton<IIdempotencySerializer>(sp =>
            SystemTextJsonIdempotencySerializer.Create(sp.GetService<IdempotencyOptions>()));
        services.TryAddSingleton<IIdempotencyContextAccessor, AsyncLocalIdempotencyContextAccessor>();
        services.TryAddSingleton<IFallbackCache>(sp =>
            new MemoryFallbackCache(sp.GetRequiredService<IOptions<IdempotencyOptions>>(), sp.GetService<TimeProvider>()));
        services.TryAddScoped(sp =>
        {
            var store = sp.GetRequiredService<IIdempotencyStore>();
            var policy = sp.GetRequiredService<IIdempotencyPolicy>();
            var serializer = sp.GetRequiredService<IIdempotencySerializer>();
            var accessor = sp.GetRequiredService<IIdempotencyContextAccessor>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<IdempotencyEngine>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyEngine>.Instance;
            var fallbackCache = sp.GetService<IFallbackCache>();
            var options = sp.GetService<IdempotencyOptions>();
            var timeProvider = sp.GetService<TimeProvider>();
            return new IdempotencyEngine(store, policy, serializer, accessor, logger, fallbackCache, options, timeProvider);
        });

        return services;
    }

    /// <summary>
    /// Registers a hosted background service that periodically purges expired idempotency records from the store.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add the service to.</param>
    /// <param name="configure">An optional delegate to configure <see cref="IdempotencyCleanupOptions"/>.</param>
    /// <returns>The same service collection instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddIdempotencyCleanupService(
        this IServiceCollection services,
        Action<IdempotencyCleanupOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var cleanupOptions = new IdempotencyCleanupOptions();
        configure?.Invoke(cleanupOptions);

        services.TryAddSingleton(cleanupOptions);
        services.AddHostedService<IdempotencyCleanupBackgroundService>();

        return services;
    }
}
